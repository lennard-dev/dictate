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
/// <param name="How">How the text came about ("online, cleaned in 600 ms", "local, no speech heard"), without the text.</param>
public sealed record Utterance(double AudioSeconds, TimeSpan TranscribeTime, TimeSpan InsertTime, int Characters, string How = "");

/// <summary>
/// Runs the dictation pipeline: trigger actions in, text out.
/// <see cref="Handle"/> and <see cref="RequestDraft"/> must be called from one thread at a time
/// (the app's control thread). Transcription and insertion run on the <see cref="IWorkQueue"/>,
/// so the microphone can open for the next utterance while the previous one is still being transcribed.
///
/// Normally a dictation is typed in one piece on release. With <see cref="Online"/> set, the audio
/// goes to the online recogniser while the user speaks and the local model only steps in when that
/// fails; without it, long dictations are transcribed locally in parts as they come. With
/// <see cref="Cleaner"/> set, the text is cleaned up before it is typed. Every online step has the
/// local result as its fallback, so a missing network costs quality, never the dictation.
///
/// With <see cref="TypePhrases"/> (and neither of those), each phrase the capture reports after a
/// pause is typed right away and the rest follows on release. <see cref="TextComposer"/> decides
/// spacing, held-back full stops, spoken commands and vocabulary. Text is inserted in the order it was spoken, and only into the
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
    // The preview shows the last few words only. Transcribing more would keep the model busy when
    // the button is released, and the real text would have to wait.
    private const int MaxDraftSamples = SampleRate * 8;
    // Fewer words than this hold nothing to clean up.
    private const int MinWordsToClean = 4;

    private readonly IAudioCapture _audio;
    private readonly Task<ISpeechEngine> _engine;
    private readonly ITextInjector _injector;
    private readonly IWorkQueue _transcriber;
    private readonly TextComposer _composer;
    private readonly ISelectionReader? _selection;
    private volatile IRewriter? _rewriter;
    private volatile IOnlineRecognizer? _online;
    private volatile ITextCleaner? _cleaner;
    private volatile bool _typePhrases;
    // The running recording's online transcription; audio blocks go there.
    private volatile IOnlineTranscription? _live;
    // Already told the user that this is down; touched only on the work queue.
    private bool _onlineDown;
    private bool _cleanerDown;
    private readonly object _gate = new();
    private bool _listening;
    private int _pending;
    private bool _draftInFlight;
    private Take? _take;
    private long _lastQueued;
    private long _cancelledThrough;

    /// <summary>One press of the button. Fields other than Cancelled and Phrases are touched only on the work queue.</summary>
    private sealed class Take(long target, bool typePhrases, IOnlineTranscription? online)
    {
        public readonly long Target = target;
        /// <summary>Type each phrase as it comes, instead of everything on release.</summary>
        public readonly bool TypePhrases = typePhrases;
        public readonly IOnlineTranscription? Online = online;
        /// <summary>The recording so far when it is typed as a whole.</summary>
        public readonly List<Part> Parts = [];
        public bool HeardVoice;
        public bool GotText;
        public volatile bool Cancelled;
        /// <summary>Phrases handed out so far (under _gate); a draft of older audio is stale.</summary>
        public int Phrases;
        public bool Begun;
        public float[]? LastSamples;
        public StringBuilder? Diverted;
        /// <summary>Text selected at the press, when rewriting: then speech is the instruction, never typed.</summary>
        public volatile string? Selection;
        public IRewriter? Rewriter;
    }

    private sealed class Part(Recording recording)
    {
        public readonly Recording Recording = recording;
        /// <summary>What the local model made of it; null = not asked yet.</summary>
        public string? Text;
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
        _audio.Captured += samples => _live?.Send(samples);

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

    /// <summary>
    /// Type phrases while the button is held. Only without <see cref="Online"/> and <see cref="Cleaner"/>,
    /// which need the whole dictation. Used from the next press on.
    /// </summary>
    public bool TypePhrases
    {
        get => _typePhrases;
        set => _typePhrases = value;
    }

    /// <summary>Transcribes online, with the local model as fallback; null = local only. Used from the next press on.</summary>
    public IOnlineRecognizer? Online
    {
        get => _online;
        set => _online = value;
    }

    /// <summary>Cleans up each dictation before it is typed; null = type it as transcribed.</summary>
    public ITextCleaner? Cleaner
    {
        get => _cleaner;
        set => _cleaner = value;
    }

    private string WithoutFillers(string text) => _removeFillers ? FillerWords.Remove(text) : text;

    private string TranscribeClean(ISpeechEngine engine, float[] samples) =>
        WithoutFillers(engine.Transcribe(samples).Trim());

    /// <summary>
    /// The local model's text for a recording. Short recordings sometimes come back empty although
    /// someone spoke; with a second of silence around them most are understood. Words the model
    /// invents for silence are dropped.
    /// </summary>
    private string TranscribeLocally(Recording recording)
    {
        var engine = _engine.GetAwaiter().GetResult();
        string text = engine.Transcribe(recording.Samples).Trim();
        if (text.Length == 0 && recording.HeardVoice == true)
        {
            var padded = new float[recording.Samples.Length + 2 * SampleRate];
            recording.Samples.CopyTo(padded, SampleRate);
            text = engine.Transcribe(padded).Trim();
        }
        return Plausibility.IsInvented(text, recording.HeardVoice) ? "" : text;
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
            if (_take.Online is { Failed: false }) return; // it sends its own previews
            _draftInFlight = true;
            take = _take;
            phrases = take.Phrases;
        }

        Recording recorded;
        try
        {
            recorded = _audio.Peek();
        }
        catch
        {
            recorded = new Recording([]);
        }
        float[] audio = recorded.Samples;
        if (audio.Length < MinDraftSamples)
        {
            lock (_gate) _draftInFlight = false;
            return;
        }
        if (audio.Length > MaxDraftSamples) audio = audio[^MaxDraftSamples..];

        _transcriber.Post(() =>
        {
            try
            {
                if (take.Cancelled) return;
                string text = _composer.ApplyVocabulary(TranscribeClean(_engine.Result, audio));
                if (Plausibility.IsInvented(text, recorded.HeardVoice)) text = "";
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
        // Before the microphone: its first blocks arrive while Start is still running.
        var online = SafeStartOnline();
        _live = online;
        try
        {
            _audio.Start();
        }
        catch (Exception e)
        {
            _live = null;
            online?.Dispose();
            Failed?.Invoke($"Could not open the microphone: {e.Message}");
            return;
        }

        bool typePhrases = _typePhrases && _online is null && _cleaner is null;
        var take = new Take(target, typePhrases, online);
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

    private IOnlineTranscription? SafeStartOnline()
    {
        try
        {
            var online = _online?.Start();
            if (online is not null)
            {
                online.Draft += text =>
                {
                    if (_live == online && IsListening)
                        Draft?.Invoke(_composer.ApplyVocabulary(WithoutFillers(text)));
                };
            }
            return online;
        }
        catch
        {
            return null; // the local model does it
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

        Recording recording;
        try
        {
            recording = _audio.Stop();
        }
        catch (Exception e)
        {
            _live?.Dispose();
            _live = null;
            SetListening(false);
            Failed?.Invoke($"Recording failed: {e.Message}");
            return;
        }

        _live?.Complete();
        _live = null;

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

        _transcriber.Post(() => Transcribe(recording, id, take, last: true));
    }

    /// <summary>A phrase finished while the button is still held: type it now, or have it ready for the release.</summary>
    private void OnPhrase(Recording phrase)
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

        _transcriber.Post(() => Transcribe(phrase, id, take, last: false));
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
                _live?.Dispose();
                _live = null;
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

    private void Transcribe(Recording recording, long id, Take take, bool last)
    {
        try
        {
            if (IsCancelled(id, take)) return;

            if (!take.Begun)
            {
                take.Begun = true;
                _composer.BeginTake(take.Target);
            }
            take.HeardVoice |= recording.HeardVoice == true;

            // Speech over a selection is an instruction: never typed, so it waits for the release too.
            if (take.TypePhrases && take.Selection is null)
                TypePhrase(recording, id, take, last);
            else
                Collect(recording, id, take, last);

            if (last && take is { HeardVoice: true, GotText: false } && !IsCancelled(id, take))
                Failed?.Invoke("Dictate heard you but could not make out any words. Please say it again.");
        }
        catch (Exception e)
        {
            Failed?.Invoke(_engine.IsFaulted || _engine.IsCanceled ? LoadFailureMessage() : $"Dictation failed: {e.Message}");
        }
        finally
        {
            if (last || take.Cancelled) take.Online?.Dispose();
            lock (_gate) _pending--;
            StatusChanged?.Invoke();
        }
    }

    private void TypePhrase(Recording recording, long id, Take take, bool last)
    {
        var clock = Stopwatch.StartNew();
        string heard = TranscribeLocally(recording);
        take.GotText |= heard.Length > 0;
        IReadOnlyList<TextEdit> edits = Compose(_engine.Result, WithoutFillers(heard), recording.Samples, take, last);
        var transcribeTime = clock.Elapsed;

        clock.Restart();
        if (edits.Count > 0 && !IsCancelled(id, take))
            Apply(edits, take);
        Report(recording.Samples.Length, transcribeTime, clock.Elapsed, edits,
            "local phrase" + (heard.Length > 0 ? "" : Emptiness(recording.HeardVoice)));
    }

    /// <summary>Gathers the parts of a dictation; on release, turns them into text and types it.</summary>
    private void Collect(Recording recording, long id, Take take, bool last)
    {
        take.Parts.Add(new Part(recording));
        if (!last)
        {
            // Without a working online recogniser, keep up while the user talks, so the release has little left to do.
            if (take.Online is null or { Failed: true }) LocalText(take);
            return;
        }

        var clock = Stopwatch.StartNew();
        var how = new StringBuilder();
        string text = WholeText(take, how);
        take.GotText = text.Length > 0;
        text = _composer.ApplyVocabulary(WithoutFillers(text));

        if (take.Selection is { } selection)
        {
            Rewrite(selection, text, recording.Samples.Length, id, take, clock);
            return;
        }
        if (!IsCancelled(id, take)) text = CleanUp(text, how);

        var edits = _composer.Piece(text, last: true, vocabularyApplied: true);
        var transcribeTime = clock.Elapsed;

        clock.Restart();
        if (edits.Count > 0 && !IsCancelled(id, take))
            Apply(edits, take);
        Report(take.Parts.Sum(p => p.Recording.Samples.Length), transcribeTime, clock.Elapsed, edits, how.ToString());
    }

    /// <summary>The online text, or the local model's when there is none.</summary>
    private string WholeText(Take take, StringBuilder how)
    {
        if (take.Online is { } online)
        {
            try
            {
                string text = online.Result().Trim();
                _onlineDown = false;
                if (text.Length > 0 || !take.HeardVoice)
                {
                    how.Append("online").Append(text.Length > 0 ? "" : ", nothing said");
                    return text;
                }
                how.Append("online found no words, ");
            }
            catch (Exception e)
            {
                how.Append($"online failed ({e.GetType().Name}), ");
                if (!_onlineDown)
                    Failed?.Invoke($"Online transcription is not working, so Dictate uses the model on this computer: {e.Message}");
                _onlineDown = true;
            }
        }

        string local = LocalText(take);
        how.Append("local");
        if (local.Length == 0) how.Append(Emptiness(take.HeardVoice));
        return local;
    }

    /// <summary>The local model's text of all parts; parts it already had are not transcribed again.</summary>
    private string LocalText(Take take)
    {
        foreach (var part in take.Parts)
            part.Text ??= TranscribeLocally(part.Recording);
        return string.Join(' ', take.Parts.Select(p => p.Text!).Where(t => t.Length > 0));
    }

    private static string Emptiness(bool? heardVoice) =>
        heardVoice == true ? ", speech heard but no words" : ", no speech heard";

    /// <summary>
    /// Has the text cleaned up, commands included. When that is off, fails or returns something that
    /// is not this text, the text stays and only the spoken commands are carried out.
    /// </summary>
    private string CleanUp(string text, StringBuilder how)
    {
        if (_cleaner is not { } cleaner || SpokenCommands.IsCommand(text) ||
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < MinWordsToClean)
            return SpokenCommands.Apply(text);

        var clock = Stopwatch.StartNew();
        try
        {
            string cleaned = cleaner.Clean(text).Trim();
            _cleanerDown = false;
            if (Plausibility.IsCleanedVersion(text, cleaned))
            {
                how.Append($", cleaned in {clock.ElapsedMilliseconds} ms");
                // In a chat or a terminal a line break can send what is there so far, so only the speaker adds them.
                return SpokenCommands.MentionsBreak(text)
                    ? cleaned
                    : string.Join(' ', cleaned.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            how.Append(", cleaned text rejected");
        }
        catch (Exception e)
        {
            how.Append($", cleaning failed after {clock.ElapsedMilliseconds} ms ({(e.InnerException ?? e).GetType().Name})");
            if (!_cleanerDown)
                Failed?.Invoke($"Cleaning up with Claude is not working, so Dictate types what it heard: {e.Message}");
            _cleanerDown = true;
        }
        return SpokenCommands.Apply(text);
    }

    private void Report(int samples, TimeSpan transcribeTime, TimeSpan insertTime, IReadOnlyList<TextEdit> edits, string how) =>
        Transcribed?.Invoke(new Utterance(samples / (double)SampleRate, transcribeTime, insertTime,
            edits.Sum(e => e.Insert.Length), how));

    /// <summary>
    /// Rewrite mode: has the selection rewritten as the spoken instruction says and pastes the result
    /// over it (it is still selected in the same window). Keeps the selection's surrounding
    /// whitespace. If the window changed, the result goes to the clipboard instead.
    /// </summary>
    private void Rewrite(string selection, string instruction, int samples, long id, Take take, Stopwatch clock)
    {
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
        Transcribed?.Invoke(new Utterance(samples / (double)SampleRate, rewriteTime, clock.Elapsed, result.Length, "rewrite"));
    }

    /// <summary>
    /// When the last phrase's full stop is held back, transcribes it together with this piece: with
    /// the whole sentence in view, the model decides whether a full stop, a comma or nothing belongs there.
    /// </summary>
    private IReadOnlyList<TextEdit> Compose(ISpeechEngine engine, string text, float[] samples, Take take, bool last)
    {
        IReadOnlyList<TextEdit>? edits = null;
        if (_composer.HeldText is { } held && take.LastSamples is { } previous &&
            text.Length > 0 && !SpokenCommands.IsCommand(text))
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
            Failed?.Invoke("The window changed while you were dictating, so Dictate stopped typing. " +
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
