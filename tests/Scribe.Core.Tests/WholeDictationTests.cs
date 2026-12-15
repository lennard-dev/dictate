using Scribe.Core.Pipeline;
using Scribe.Core.Trigger;

namespace Scribe.Core.Tests;

/// <summary>
/// Dictations typed in one piece on release: local, online with the local model as fallback, and
/// cleaned up by a language model. Also what happens to invented words and empty results.
/// </summary>
public class WholeDictationTests
{
    private readonly FakeAudio _audio = new();
    private readonly FakeEngine _engine = new();
    private readonly FakeInjector _injector = new();
    private readonly ManualQueue _queue = new();
    private readonly FakeOnline _online = new();
    private readonly FakeCleaner _cleaner = new();
    private readonly List<string> _failures = [];
    private readonly List<string> _drafts = [];
    private readonly List<Utterance> _done = [];

    private DictationController Create(bool online = false, bool clean = false, Task<ISpeechEngine>? engine = null)
    {
        var c = new DictationController(_audio, engine ?? Task.FromResult<ISpeechEngine>(_engine), _injector, _queue)
        {
            Online = online ? _online : null,
            Cleaner = clean ? _cleaner : null,
        };
        c.Failed += _failures.Add;
        c.Draft += _drafts.Add;
        c.Transcribed += _done.Add;
        return c;
    }

    private void Dictate(DictationController c, params float[][] phrases)
    {
        c.Handle(TriggerAction.StartRecording);
        foreach (var phrase in phrases) _audio.Speak(phrase, true);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();
    }

    // ----- Local -----

    [Fact]
    public void Nothing_is_typed_before_the_release()
    {
        _engine.Reply = s => s.Length == 3 ? "Erster Teil." : "Zweiter Teil.";
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3], true);
        _queue.RunAll();
        Assert.Equal("", _injector.Field);

        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();
        Assert.Equal(["Erster Teil. Zweiter Teil."], _injector.Inserted);
    }

    [Theory]
    [InlineData("Yeah.")]
    [InlineData("Okay.")]
    [InlineData("Thank you.")]
    public void Words_invented_for_silence_are_not_typed(string invented)
    {
        _engine.Reply = _ => invented;
        _audio.HeardVoice = false;

        Dictate(Create());

        Assert.Equal("", _injector.Field);
        Assert.Empty(_failures);
    }

    [Fact]
    public void Words_invented_for_the_silence_after_a_phrase_are_not_typed()
    {
        _engine.Reply = s => s.Length == 3 ? "Bis morgen." : "Yeah.";
        _audio.HeardVoice = false;
        var typing = Create();
        typing.TypePhrases = true;

        Dictate(typing, new float[3]);

        Assert.Equal("Bis morgen.", _injector.Field);
    }

    [Fact]
    public void A_short_answer_that_was_heard_is_typed()
    {
        _engine.Reply = _ => "Yeah.";
        _audio.HeardVoice = true;

        Dictate(Create());

        Assert.Equal("Yeah.", _injector.Field);
    }

    [Fact]
    public void Quiet_speech_the_detector_missed_is_still_typed()
    {
        _engine.Reply = _ => "Das war ganz leise gesprochen.";
        _audio.HeardVoice = false;

        Dictate(Create());

        Assert.Equal("Das war ganz leise gesprochen.", _injector.Field);
    }

    [Fact]
    public void An_empty_result_for_speech_is_tried_again_with_silence_around_it()
    {
        _engine.Reply = s => s.Length > _audio.Recorded.Length ? "Doch verstanden." : "";
        _audio.HeardVoice = true;

        Dictate(Create());

        Assert.Equal("Doch verstanden.", _injector.Field);
        Assert.Empty(_failures);
    }

    [Fact]
    public void Speech_that_stays_empty_is_reported()
    {
        _engine.Reply = _ => "";
        _audio.HeardVoice = true;

        Dictate(Create());

        Assert.Equal("", _injector.Field);
        Assert.Contains("could not make out", Assert.Single(_failures));
    }

    [Fact]
    public void A_press_without_speech_is_not_reported()
    {
        _engine.Reply = _ => "";
        _audio.HeardVoice = false;

        Dictate(Create());

        Assert.Empty(_failures);
    }

    [Fact]
    public void Commands_between_sentences_still_work()
    {
        _engine.Reply = _ => "Hallo Anna. Neue Zeile. Bis morgen.";

        Dictate(Create());

        Assert.Equal("Hallo Anna.\nBis morgen.", _injector.Field);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "Yeah.")]
    public void The_preview_does_not_show_words_invented_for_silence(bool heardVoice, string shown)
    {
        _engine.Reply = _ => "Yeah.";
        _audio.HeardVoice = heardVoice;
        _audio.Pending = new float[8_000];
        var c = Create();
        c.Handle(TriggerAction.StartRecording);

        c.RequestDraft();
        _queue.RunAll();

        Assert.Equal([shown], _drafts);
    }

    // ----- Online -----

    [Fact]
    public void Online_text_is_typed_and_the_local_model_stays_idle()
    {
        _online.Text = "Online verstanden.";
        var c = Create(online: true);

        Dictate(c, new float[3]);

        Assert.Equal("Online verstanden.", _injector.Field);
        Assert.Empty(_engine.Calls);
        Assert.Empty(_failures);
        Assert.True(_online.Sessions.Single().Disposed);
    }

    [Fact]
    public void Every_block_goes_online_including_audio_from_before_the_microphone_call_returned()
    {
        _audio.OnStart = () => _audio.Capture(new float[1]);
        _audio.OnStop = () => _audio.Capture(new float[3]);
        var c = Create(online: true);
        c.Handle(TriggerAction.StartRecording);
        _audio.Capture(new float[2]);
        c.Handle(TriggerAction.StopAndTranscribe);

        var session = _online.Sessions.Single();
        Assert.Equal([1, 2, 3], session.Sent.Select(b => b.Length));
        Assert.True(session.Completed);
    }

    [Fact]
    public void When_online_fails_the_same_recording_is_transcribed_locally()
    {
        _online.Throws = new TimeoutException("too slow");
        _engine.Reply = s => s.Length == 3 ? "Erster Teil." : "Zweiter Teil.";
        var c = Create(online: true);

        Dictate(c, new float[3]);

        Assert.Equal("Erster Teil. Zweiter Teil.", _injector.Field);
        Assert.Contains("too slow", Assert.Single(_failures));
    }

    [Fact]
    public void A_lasting_online_outage_is_reported_once_until_it_works_again()
    {
        _online.Throws = new TimeoutException("too slow");
        var c = Create(online: true);
        Dictate(c);
        Dictate(c);
        Assert.Single(_failures);

        _online.Throws = null;
        Dictate(c);
        _online.Throws = new TimeoutException("too slow");
        Dictate(c);
        Assert.Equal(2, _failures.Count);
    }

    [Fact]
    public void When_online_cannot_even_start_dictation_works_locally()
    {
        _online.StartThrows = new InvalidOperationException("no network");
        _engine.Reply = _ => "Lokal.";

        Dictate(Create(online: true));

        Assert.Equal("Lokal.", _injector.Field);
    }

    [Fact]
    public void Online_silence_for_heard_speech_falls_back_to_the_local_model()
    {
        _online.Text = "";
        _audio.HeardVoice = true;
        _engine.Reply = _ => "Lokal gehört.";

        Dictate(Create(online: true));

        Assert.Equal("Lokal gehört.", _injector.Field);
    }

    [Fact]
    public void Online_silence_without_speech_types_nothing()
    {
        _online.Text = "";
        _audio.HeardVoice = false;

        Dictate(Create(online: true));

        Assert.Equal("", _injector.Field);
        Assert.Empty(_engine.Calls);
    }

    [Fact]
    public void Online_dictation_does_not_wait_for_the_local_model_to_load()
    {
        _online.Text = "Schon da.";

        Dictate(Create(online: true, engine: new TaskCompletionSource<ISpeechEngine>().Task));

        Assert.Equal("Schon da.", _injector.Field);
    }

    [Fact]
    public void Online_previews_replace_the_local_ones()
    {
        var c = Create(online: true);
        c.Replacements = [new Replacement("open ai", "OpenAI")];
        c.Handle(TriggerAction.StartRecording);
        _audio.Pending = new float[8_000];

        c.RequestDraft();
        _queue.RunAll();
        _online.Sessions.Single().Say("Wir nutzen open ai");

        Assert.Empty(_engine.Calls);
        Assert.Equal(["Wir nutzen OpenAI"], _drafts);
    }

    [Fact]
    public void A_late_online_preview_is_not_shown_after_the_release()
    {
        var c = Create(online: true);
        Dictate(c);
        _drafts.Clear();

        _online.Sessions.Single().Say("zu spät");

        Assert.Empty(_drafts);
    }

    [Fact]
    public void Once_online_failed_previews_come_from_the_local_model()
    {
        _engine.Reply = _ => "Lokale Vorschau";
        var c = Create(online: true);
        c.Handle(TriggerAction.StartRecording);
        _online.Sessions.Single().Failed = true;
        _audio.Pending = new float[8_000];

        c.RequestDraft();
        _queue.RunAll();

        Assert.Equal(["Lokale Vorschau"], _drafts);
    }

    [Fact]
    public void Escape_drops_the_online_transcription()
    {
        var c = Create(online: true);
        c.Handle(TriggerAction.StartRecording);

        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.True(_online.Sessions.Single().Disposed);
        Assert.Equal("", _injector.Field);
    }

    [Fact]
    public void A_microphone_failure_drops_the_online_transcription()
    {
        _audio.OnStart = () => throw new InvalidOperationException("no microphone");

        Create(online: true).Handle(TriggerAction.StartRecording);

        Assert.True(_online.Sessions.Single().Disposed);
    }

    // ----- Cleaning up -----

    [Fact]
    public void The_dictation_is_cleaned_up_after_the_vocabulary()
    {
        _engine.Reply = _ => "Wir treffen open ai am Montag. Nein am Dienstag.";
        _cleaner.Reply = _ => "Wir treffen OpenAI am Dienstag.";
        var c = Create(clean: true);
        c.Replacements = [new Replacement("open ai", "OpenAI")];

        Dictate(c);

        Assert.Equal(["Wir treffen OpenAI am Montag. Nein am Dienstag."], _cleaner.Calls);
        Assert.Equal("Wir treffen OpenAI am Dienstag.", _injector.Field);
    }

    [Fact]
    public void When_cleaning_fails_the_dictation_is_typed_as_it_was()
    {
        _engine.Reply = _ => "Das das soll trotzdem ankommen.";
        _cleaner.Throws = new TimeoutException("too slow");
        var c = Create(clean: true);

        Dictate(c);
        Dictate(c);

        Assert.Equal("Das das soll trotzdem ankommen. Das das soll trotzdem ankommen.", _injector.Field);
        Assert.Single(_failures);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Paris is the capital of France, with about two million inhabitants in the city proper.")]
    public void An_answer_or_nothing_instead_of_the_cleaned_text_is_ignored(string reply)
    {
        _engine.Reply = _ => "What is the capital of France?";
        _cleaner.Reply = _ => reply;

        Dictate(Create(clean: true));

        Assert.Equal("What is the capital of France?", _injector.Field);
    }

    [Theory]
    [InlineData("Ja, klar.")]
    [InlineData("Neue Zeile.")]
    public void Short_texts_and_commands_are_not_sent_for_cleaning(string text)
    {
        _engine.Reply = _ => text;

        Dictate(Create(clean: true));

        Assert.Empty(_cleaner.Calls);
    }

    [Theory]
    [InlineData("Das das ist der erste Satz. Das ist der zweite.", "Das ist der erste Satz.\n\nDas ist der zweite.", "Das ist der erste Satz. Das ist der zweite.")]
    [InlineData("Das das ist der erste Satz neue Zeile das ist der zweite.", "Das ist der erste Satz.\nDas ist der zweite.", "Das ist der erste Satz.\nDas ist der zweite.")]
    public void Cleaning_adds_line_breaks_only_when_one_was_dictated(string spoken, string cleaned, string typed)
    {
        // In a chat or a terminal a line break can send what is there so far.
        _engine.Reply = _ => spoken;
        _cleaner.Reply = _ => cleaned;

        Dictate(Create(clean: true));

        Assert.Equal(typed, _injector.Field);
    }

    [Fact]
    public void A_rewrite_instruction_is_not_cleaned()
    {
        var rewriter = new FakeRewriter();
        var c = new DictationController(_audio, Task.FromResult<ISpeechEngine>(_engine), _injector, _queue,
            selection: new FakeSelection()) { Online = _online, Cleaner = _cleaner, Rewriter = rewriter };
        _online.Text = "Mach es bitte etwas förmlicher.";

        Dictate(c);

        Assert.Empty(_cleaner.Calls);
        Assert.Equal("Mach es bitte etwas förmlicher.", rewriter.Instruction);
        Assert.Equal("Umgeschrieben.", _injector.Field);
    }

    [Fact]
    public void The_report_says_how_it_was_transcribed_but_not_what()
    {
        _online.Text = "Ein geheimer Satz hier.";
        _cleaner.Reply = t => t;

        Dictate(Create(online: true, clean: true));

        string how = Assert.Single(_done).How;
        Assert.Contains("online", how);
        Assert.Contains("cleaned", how);
        Assert.DoesNotContain("geheim", how);
    }

    // ----- Fakes -----

    private sealed class FakeAudio : IAudioCapture
    {
        public Action? OnStart, OnStop;
        public bool? HeardVoice;
        public readonly float[] Recorded = new float[16_000];
        public float[] Pending = [];

        public void Start() => OnStart?.Invoke();

        public Recording Stop()
        {
            OnStop?.Invoke();
            return new Recording(Recorded, HeardVoice);
        }

        public void Discard() { }
        public Recording Peek() => new(Pending, HeardVoice);
        public event Action<Recording>? Phrase;
        public event Action<float[]>? Captured;
        public void Speak(float[] phrase, bool? heardVoice) => Phrase?.Invoke(new Recording(phrase, heardVoice));
        public void Capture(float[] block) => Captured?.Invoke(block);
    }

    private sealed class FakeEngine : ISpeechEngine
    {
        public Func<float[], string> Reply = _ => "Lokaler Text.";
        public readonly List<float[]> Calls = [];
        public string Name => "fake";

        public string Transcribe(float[] samples)
        {
            Calls.Add(samples);
            return Reply(samples);
        }

        public void Dispose() { }
    }

    private sealed class FakeOnline : IOnlineRecognizer
    {
        public string Text = "Online.";
        public Exception? Throws, StartThrows;
        public readonly List<Session> Sessions = [];

        public IOnlineTranscription Start()
        {
            if (StartThrows is not null) throw StartThrows;
            var session = new Session(this);
            Sessions.Add(session);
            return session;
        }

        public sealed class Session(FakeOnline owner) : IOnlineTranscription
        {
            public readonly List<float[]> Sent = [];
            public bool Completed, Disposed;
            public event Action<string>? Draft;
            public bool Failed { get; set; }
            public void Send(float[] samples) => Sent.Add(samples);
            public void Complete() => Completed = true;
            public string Result() => owner.Throws is { } e ? throw e : owner.Text;
            public void Say(string text) => Draft?.Invoke(text);
            public void Dispose() => Disposed = true;
        }
    }

    private sealed class FakeCleaner : ITextCleaner
    {
        public Func<string, string> Reply = t => t;
        public Exception? Throws;
        public readonly List<string> Calls = [];

        public string Clean(string text)
        {
            Calls.Add(text);
            return Throws is { } e ? throw e : Reply(text);
        }
    }

    private sealed class FakeSelection : ISelectionReader
    {
        public string SelectedText() => "markiert";
    }

    private sealed class FakeRewriter : IRewriter
    {
        public string? Instruction;

        public string Rewrite(string selection, string instruction)
        {
            Instruction = instruction;
            return "Umgeschrieben.";
        }
    }

    private sealed class FakeInjector : ITextInjector
    {
        public readonly List<string> Inserted = [];
        public string Field = "";
        public long CurrentTarget() => 1;
        public void Insert(string text)
        {
            Inserted.Add(text);
            Field += text;
        }
        public void DeleteBack(int count) => Field = Field[..^count];
        public void DeleteWord() { }
        public void PressEnter() { }
        public void CopyToClipboard(string text) { }
    }

    private sealed class ManualQueue : IWorkQueue
    {
        private readonly Queue<Action> _jobs = new();
        public void Post(Action job) => _jobs.Enqueue(job);
        public void RunAll()
        {
            while (_jobs.TryDequeue(out var job)) job();
        }
    }
}
