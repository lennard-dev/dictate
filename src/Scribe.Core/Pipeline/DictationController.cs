using System.Diagnostics;
using System.Text;
using Scribe.Core.Trigger;

namespace Scribe.Core.Pipeline;

public enum DictationStatus
{
    /// <summary>The speech model is still loading. Recording already works; transcription waits.</summary>
    Loading,
    Idle,
    Listening,
    Transcribing,
    /// <summary>The speech model failed to load. Nothing can be transcribed.</summary>
    Error,
}

/// <summary>Timings of one finished utterance. Deliberately carries no text, so logs stay private.</summary>
public sealed record Utterance(double AudioSeconds, TimeSpan TranscribeTime, TimeSpan InsertTime, int Characters);

/// <summary>
/// Runs the dictation pipeline: trigger actions in, text out.
/// <see cref="Handle"/> and <see cref="RequestDraft"/> must be called from one thread at a time
/// (the app's control thread). Transcription and insertion run on the <see cref="IWorkQueue"/>,
/// so the microphone can open for the next utterance while the previous one is still being transcribed.
/// While the button is held, each phrase the capture reports after a pause is typed right away;
/// the rest follows on release. <see cref="TextComposer"/> decides spacing, held-back full stops,
/// spoken commands and vocabulary. Text is inserted in the order it was spoken, and only into the
/// window that was in front when the button was pressed: if another window is in front by then,
/// the rest of that recording goes to the clipboard instead, so dictation never lands somewhere
/// the user did not aim it.
///
/// With a <see cref="Rewriter"/> set (the user entered an API key) and text selected when the
/// button is pressed, what is said is not typed: it is the instruction for rewriting the selection,
/// and the rewritten text is pasted over it on release.
/// </summary>
public sealed class DictationController
{
    private const int SampleRate = 16_000;
    // A merged transcription uses at most this much of the previous phrase.
    private const int MaxContextSamples = SampleRate * 10;
    // Drafts start once this much new audio is there.
    private const int MinDraftSamples = SampleRate * 3 / 10;

    private readonly IAudioCapture _audio;
    private readonly Task<ISpeechEngine> _engine;
    private readonly ITextInjector _injector;
    private readonly IWorkQueue _transcriber;
    private readonly TextComposer _composer;
    private readonly ISelectionReader? _selection;
    private volatile IRewriter? _rewriter;
    private readonly object _gate = new();
    private bool _listening;
    private int _pending;
    private bool _draftInFlight;
    private Take? _take;
    private long _lastQueued;
    private long _cancelledThrough;

    /// <summary>One press of the button. Fields other than Cancelled and Phrases are touched only on the work queue.</summary>
    private sealed class Take(long target)
    {
        public readonly long Target = target;
        public volatile bool Cancelled;
        /// <summary>Phrases handed out so far (under _gate); a draft of older audio is stale.</summary>
        public int Phrases;
        public bool Begun;
        public float[]? LastSamples;
        public StringBuilder? Diverted;
        /// <summary>Text selected at the press, when rewriting: then speech is the instruction, never typed.</summary>
        public volatile string? Selection;
        public IRewriter? Rewriter;
        public StringBuilder? Instruction;
    }

    public DictationController(IAudioCapture audio, Task<ISpeechEngine> engine, ITextInjector injector, IWorkQueue transcriber,
        Func<long>? nowMs = null, ISelectionReader? selection = null)
    {
        _selection = selection;
        _audio = audio;
        _engine = engine;
        _injector = injector;
        _transcriber = transcriber;
        _composer = new TextComposer(nowMs ?? (() => Environment.TickCount64));
        _audio.Phrase += OnPhrase;

        if (!_engine.IsCompleted)
        {
            _engine.ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled)
                    Failed?.Invoke(LoadFailureMessage());
                StatusChanged?.Invoke();
            }, TaskScheduler.Default);
        }
    }

    /// <summary>Raised on any thread when <see cref="Status"/> may have changed. Read Status from the handler.</summary>
    public event Action? StatusChanged;

    /// <summary>Raised on any thread with a message for the user.</summary>
    public event Action<string>? Failed;

    /// <summary>Raised on the work queue after an utterance was inserted (or came back empty).</summary>
    public event Action<Utterance>? Transcribed;

    /// <summary>
    /// Raised on the work queue with a preview of what is being said right now, before the pause
    /// that types it. Empty when there is nothing to preview. For display only: never log it.
    /// </summary>
    public event Action<string>? Draft;

    /// <summary>The user's vocabulary. Set from any thread; used from the next piece on.</summary>
    public IReadOnlyList<Replacement> Replacements
    {
        get => _replacements;
        set
        {
            _replacements = value;
            _transcriber.Post(() => _composer.Replacements = value);
        }
    }

    private IReadOnlyList<Replacement> _replacements = [];

    /// <summary>Drop hesitation sounds ("uh", "ähm") from everything transcribed. See <see cref="FillerWords"/>.</summary>
    public bool RemoveFillers
    {
        get => _removeFillers;
        set => _removeFillers = value;
    }

    private volatile bool _removeFillers;

    private string TranscribeClean(ISpeechEngine engine, float[] samples)
    {
        string text = engine.Transcribe(samples).Trim();
        return _removeFillers ? FillerWords.Remove(text) : text;
    }

    /// <summary>Rewrites selected text; null (no API key) turns rewriting off. Set from any thread; used from the next press on.</summary>
    public IRewriter? Rewriter
    {
        get => _rewriter;
        set => _rewriter = value;
    }

    public DictationStatus Status
    {
        get
        {
            lock (_gate)
            {
                if (_engine.IsFaulted || _engine.IsCanceled) return DictationStatus.Error;
                if (_listening) return DictationStatus.Listening;
                if (_pending > 0) return DictationStatus.Transcribing;
                if (!_engine.IsCompleted) return DictationStatus.Loading;
                return DictationStatus.Idle;
            }
        }
    }

    /// <summary>True while the latest press is a rewrite of selected text, until it is done (for the indicator).</summary>
    public bool Rewriting
    {
        get { lock (_gate) return _take?.Selection is not null && (_listening || _pending > 0); }
    }

    /// <summary>True while recording or while text is still to be inserted: Escape then cancels.</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _listening || _pending > 0; }
    }

    public void Handle(TriggerAction action)
    {
        switch (action)
        {
            case TriggerAction.StartRecording:
                StartRecording();
                break;
            case TriggerAction.StopAndTranscribe:
                StopAndTranscribe();
                break;
            case TriggerAction.Cancel:
                Cancel();
                break;
        }
    }

    /// <summary>
    /// The delete-word button: Ctrl+Backspace in the window in front. Queued behind text still being
    /// typed, so it deletes from what the user will see. Since the text was edited by hand, the next
    /// dictation starts fresh. Call from any thread.
    /// </summary>
    public void DeleteWord() => EditByHand(_injector.DeleteWord, "Could not delete the word");

    /// <summary>
    /// The send button: Enter in the window in front, queued behind text still being typed, so a
    /// message is never sent before its last sentence is in. The next dictation starts fresh.
    /// Call from any thread.
    /// </summary>
    public void PressEnter() => EditByHand(_injector.PressEnter, "Could not press Enter");

    private void EditByHand(Action press, string failure)
    {
        _transcriber.Post(() =>
        {
            try
            {
                _composer.Forget();
                press();
            }
            catch (Exception e)
            {
                Failed?.Invoke($"{failure}: {e.Message}");
            }
        });
    }

    /// <summary>
    /// Call every few hundred milliseconds while listening. Transcribes what is being said since the
    /// last pause and raises <see cref="Draft"/>, but only when no real text is waiting, so drafts
    /// never delay typing.
    /// </summary>
    public void RequestDraft()
    {
        if (!_engine.IsCompletedSuccessfully) return;

        Take take;
        int phrases;
        lock (_gate)
        {
            if (!_listening || _take is null || _pending > 0 || _draftInFlight) return;
            _draftInFlight = true;
            take = _take;
            phrases = take.Phrases;
        }

        float[] audio;
        try
        {
            audio = _audio.Peek();
        }
        catch
        {
            audio = [];
        }
        if (audio.Length < MinDraftSamples)
        {
            lock (_gate) _draftInFlight = false;
            return;
        }

        _transcriber.Post(() =>
        {
            try
            {
                if (take.Cancelled) return;
                string text = _composer.ApplyVocabulary(TranscribeClean(_engine.Result, audio));
                bool current;
                lock (_gate) current = _listening && _take == take && take.Phrases == phrases;
                if (current) Draft?.Invoke(text);
            }
            catch
            {
                // A failed preview is not worth a message; the real transcription reports errors.
            }
            finally
            {
                lock (_gate) _draftInFlight = false;
            }
        });
    }

    private void StartRecording()
    {
        if (_engine.IsFaulted || _engine.IsCanceled)
        {
            Failed?.Invoke(LoadFailureMessage());
            return;
        }

        long target = SafeCurrentTarget();
        try
        {
            _audio.Start();
        }
        catch (Exception e)
        {
            Failed?.Invoke($"Could not open the microphone: {e.Message}");
            return;
        }

        var take = new Take(target);
        lock (_gate)
        {
            _take = take;
            _listening = true;
        }
        StatusChanged?.Invoke();

        // After the microphone is open, so reading the selection never delays the recording.
        if (_rewriter is { } rewriter && SafeSelectedText() is { } selected)
        {
            take.Rewriter = rewriter;
            take.Selection = selected;
            StatusChanged?.Invoke();
        }
    }

    private string? SafeSelectedText()
    {
        try
        {
            string? text = _selection?.SelectedText();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private void StopAndTranscribe()
    {
        if (!IsListening) return;

        float[] samples;
        try
        {
            samples = _audio.Stop();
        }
        catch (Exception e)
        {
            SetListening(false);
            Failed?.Invoke($"Recording failed: {e.Message}");
            return;
        }

        long id;
        Take take;
        lock (_gate)
        {
            _listening = false;
            _pending++;
            id = ++_lastQueued;
            take = _take!;
        }
        StatusChanged?.Invoke();
        Draft?.Invoke("");

        _transcriber.Post(() => Transcribe(samples, id, take, last: true));
    }

    /// <summary>A phrase finished while the button is still held: type it now.</summary>
    private void OnPhrase(float[] samples)
    {
        long id;
        Take take;
        lock (_gate)
        {
            if (!_listening || _take is null) return;
            _pending++;
            id = ++_lastQueued;
            take = _take;
            take.Phrases++;
        }
        Draft?.Invoke("");

        _transcriber.Post(() => Transcribe(samples, id, take, last: false));
    }

    /// <summary>Discards the recording, or, when none is running, every utterance not yet inserted.</summary>
    private void Cancel()
    {
        if (IsListening)
        {
            lock (_gate) _take!.Cancelled = true;
            try
            {
                _audio.Discard();
            }
            finally
            {
                SetListening(false);
                Draft?.Invoke("");
            }
            return;
        }

        lock (_gate) _cancelledThrough = _lastQueued;
    }

    private bool IsCancelled(long id, Take take)
    {
        lock (_gate) return take.Cancelled || id <= _cancelledThrough;
    }

    private void Transcribe(float[] samples, long id, Take take, bool last)
    {
        try
        {
            if (IsCancelled(id, take)) return;
            var engine = _engine.GetAwaiter().GetResult();

            if (!take.Begun)
            {
                take.Begun = true;
                _composer.BeginTake(take.Target);
            }

            var clock = Stopwatch.StartNew();
            string text = TranscribeClean(engine, samples);
            if (take.Selection is { } selection)
            {
                Rewrite(selection, text, samples, id, take, last, clock);
                return;
            }
            IReadOnlyList<TextEdit> edits = Compose(engine, text, samples, take, last);
            var transcribeTime = clock.Elapsed;

            clock.Restart();
            if (edits.Count > 0 && !IsCancelled(id, take))
                Apply(edits, take);
            var insertTime = clock.Elapsed;

            Transcribed?.Invoke(new Utterance(samples.Length / (double)SampleRate, transcribeTime, insertTime,
                edits.Sum(e => e.Insert.Length)));
        }
        catch (Exception e)
        {
            Failed?.Invoke(_engine.IsCompletedSuccessfully ? $"Dictation failed: {e.Message}" : LoadFailureMessage());
        }
        finally
        {
            lock (_gate) _pending--;
            StatusChanged?.Invoke();
        }
    }

    /// <summary>
    /// Rewrite mode: collects the spoken instruction; on release, has the selection rewritten and
    /// pastes the result over it (it is still selected in the same window). Keeps the selection's
    /// surrounding whitespace. If the window changed, the result goes to the clipboard instead.
    /// </summary>
    private void Rewrite(string selection, string text, float[] samples, long id, Take take, bool last, Stopwatch clock)
    {
        text = _composer.ApplyVocabulary(text);
        if (text.Length > 0)
        {
            take.Instruction ??= new StringBuilder();
            if (take.Instruction.Length > 0) take.Instruction.Append(' ');
            take.Instruction.Append(text);
        }
        if (!last) return;

        string instruction = take.Instruction?.ToString() ?? "";
        if (instruction.Length == 0 || IsCancelled(id, take)) return;

        string result;
        try
        {
            result = take.Rewriter!.Rewrite(selection, instruction).Trim();
        }
        catch (Exception e)
        {
            Failed?.Invoke($"Rewrite failed: {e.Message}");
            return;
        }
        var rewriteTime = clock.Elapsed;
        if (result.Length == 0 || IsCancelled(id, take)) return;

        string lead = selection[..(selection.Length - selection.TrimStart().Length)];
        string trail = selection[selection.TrimEnd().Length..];
        result = lead + result + trail;

        clock.Restart();
        _composer.Forget();
        if (take.Target == 0 || _injector.CurrentTarget() == take.Target)
        {
            _injector.Insert(result);
        }
        else
        {
            _injector.CopyToClipboard(result);
            Failed?.Invoke("The window changed while the text was being rewritten. " +
                           "The result is on the clipboard: select the text again and press Ctrl+V.");
        }
        Transcribed?.Invoke(new Utterance(samples.Length / (double)SampleRate, rewriteTime, clock.Elapsed, result.Length));
    }

    /// <summary>
    /// When the last phrase's full stop is held back, transcribes it together with this piece: with
    /// the whole sentence in view, the model decides whether a full stop, a comma or nothing belongs there.
    /// </summary>
    private IReadOnlyList<TextEdit> Compose(ISpeechEngine engine, string text, float[] samples, Take take, bool last)
    {
        IReadOnlyList<TextEdit>? edits = null;
        if (_composer.HeldText is { } held && take.LastSamples is { } previous &&
            text.Length > 0 && !TextComposer.IsCommand(text))
        {
            int from = Math.Max(0, previous.Length - MaxContextSamples);
            var both = new float[previous.Length - from + samples.Length];
            previous.AsSpan(from).CopyTo(both);
            samples.CopyTo(both, previous.Length - from);

            if (TextMerge.TryRemainder(held, TranscribeClean(engine, both), out string remainder))
                edits = _composer.Continue(remainder, last);
        }

        edits ??= _composer.Piece(text, last);
        if (text.Length > 0) take.LastSamples = samples;
        return edits;
    }

    /// <summary>Types the edits, or once the window has changed, collects the rest of the take on the clipboard.</summary>
    private void Apply(IReadOnlyList<TextEdit> edits, Take take)
    {
        if (take.Diverted is null && (take.Target == 0 || _injector.CurrentTarget() == take.Target))
        {
            var typing = new StringBuilder();
            foreach (var edit in edits)
            {
                if (edit.DeleteBack > 0)
                {
                    if (typing.Length > 0)
                    {
                        _injector.Insert(typing.ToString());
                        typing.Clear();
                    }
                    _injector.DeleteBack(edit.DeleteBack);
                }
                typing.Append(edit.Insert);
            }
            if (typing.Length > 0) _injector.Insert(typing.ToString());
            return;
        }

        bool firstDiverted = take.Diverted is null;
        take.Diverted ??= new StringBuilder();
        foreach (var edit in edits)
        {
            int delete = Math.Min(edit.DeleteBack, take.Diverted.Length);
            take.Diverted.Remove(take.Diverted.Length - delete, delete);
            take.Diverted.Append(edit.Insert);
        }
        // Without what the original window already got: a leading space or a held-back full stop.
        _injector.CopyToClipboard(take.Diverted.ToString().TrimStart(' ', '.', ','));

        if (firstDiverted)
            Failed?.Invoke("The window changed while you were dictating, so Scribe stopped typing. " +
                           "The rest is on the clipboard: press Ctrl+V to paste it.");
    }

    private long SafeCurrentTarget()
    {
        try
        {
            return _injector.CurrentTarget();
        }
        catch
        {
            return 0;
        }
    }

    private bool IsListening
    {
        get { lock (_gate) return _listening; }
    }

    private void SetListening(bool listening)
    {
        lock (_gate) _listening = listening;
        StatusChanged?.Invoke();
    }

    private string LoadFailureMessage()
    {
        var error = _engine.Exception?.GetBaseException();
        return $"Speech model failed to load: {error?.Message ?? "cancelled"}";
    }
}
