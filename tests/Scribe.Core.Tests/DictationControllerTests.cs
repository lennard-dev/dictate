using Scribe.Core.Pipeline;
using Scribe.Core.Trigger;

namespace Scribe.Core.Tests;

public class DictationControllerTests
{
    private readonly FakeAudio _audio = new();
    private readonly FakeEngine _engine = new();
    private readonly FakeInjector _injector = new();
    private readonly ManualQueue _queue = new();
    private readonly List<string> _failures = [];
    private readonly FakeSelection _selection = new();
    private readonly FakeRewriter _rewriter = new();

    private DictationController Create(Task<ISpeechEngine>? engine = null)
    {
        var controller = new DictationController(
            _audio, engine ?? Task.FromResult<ISpeechEngine>(_engine), _injector, _queue, selection: _selection)
        {
            TypePhrases = true,
        };
        controller.Failed += _failures.Add;
        return controller;
    }

    // ----- Rewriting selected text with Claude -----

    [Fact]
    public void Selected_text_is_rewritten_as_the_spoken_instruction_says()
    {
        _selection.Text = "hallo wie gets dir";
        _engine.Reply = _ => "Mach es förmlich.";
        _rewriter.Reply = (_, _) => "Guten Tag, wie geht es Ihnen?";
        var c = Create();
        c.Rewriter = _rewriter;

        Dictate(c);

        Assert.Equal([("hallo wie gets dir", "Mach es förmlich.")], _rewriter.Calls);
        Assert.Equal(["Guten Tag, wie geht es Ihnen?"], _injector.Inserted);
        Assert.Empty(_failures);
    }

    [Fact]
    public void Phrases_spoken_while_held_become_one_instruction_and_are_never_typed()
    {
        _selection.Text = "text";
        _engine.Reply = s => s.Length == 3 ? "Mach es förmlich." : "Und korrigiere Tippfehler.";
        var c = Create();
        c.Rewriter = _rewriter;
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        _queue.RunAll();

        Assert.Empty(_injector.Inserted);

        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal("Mach es förmlich. Und korrigiere Tippfehler.", _rewriter.Calls.Single().Instruction);
        Assert.Equal([_rewriter.Reply("text", "")], _injector.Inserted);
    }

    [Fact]
    public void Without_a_key_the_selection_is_not_read_and_dictation_types_over_it()
    {
        _selection.Text = "markiert";
        _engine.Reply = _ => "Neuer Text.";
        var c = Create();

        Dictate(c);

        Assert.Equal(0, _selection.Reads);
        Assert.Equal(["Neuer Text."], _injector.Inserted);
    }

    [Fact]
    public void Without_a_selection_it_is_normal_dictation()
    {
        _selection.Text = null;
        _engine.Reply = _ => "Hallo.";
        var c = Create();
        c.Rewriter = _rewriter;

        Dictate(c);

        Assert.Equal(1, _selection.Reads);
        Assert.Empty(_rewriter.Calls);
        Assert.Equal(["Hallo."], _injector.Inserted);
    }

    [Fact]
    public void A_failed_rewrite_leaves_the_selection_alone_and_says_why()
    {
        _selection.Text = "text";
        _rewriter.Throws = new HttpRequestException("401 invalid x-api-key");
        var c = Create();
        c.Rewriter = _rewriter;

        Dictate(c);

        Assert.Empty(_injector.Inserted);
        Assert.Single(_failures, f => f.StartsWith("Rewrite failed") && f.Contains("401"));
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void An_empty_instruction_changes_nothing()
    {
        _selection.Text = "text";
        _engine.Reply = _ => "  ";
        var c = Create();
        c.Rewriter = _rewriter;

        Dictate(c);

        Assert.Empty(_rewriter.Calls);
        Assert.Empty(_injector.Inserted);
    }

    [Fact]
    public void Escape_before_the_rewrite_is_done_inserts_nothing()
    {
        _selection.Text = "text";
        var c = Create();
        c.Rewriter = _rewriter;
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);

        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.Empty(_injector.Inserted);
    }

    [Fact]
    public void When_the_window_changed_the_rewrite_goes_to_the_clipboard()
    {
        _selection.Text = "text";
        _injector.Target = 100;
        _rewriter.Reply = (_, _) => "Besser.";
        var c = Create();
        c.Rewriter = _rewriter;
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);

        _injector.Target = 200;
        _queue.RunAll();

        Assert.Empty(_injector.Inserted);
        Assert.Equal(["Besser."], _injector.Copied);
        Assert.Single(_failures, f => f.Contains("clipboard"));
    }

    [Fact]
    public void Rewriting_is_reported_while_the_instruction_is_spoken_and_rewritten()
    {
        _selection.Text = "text";
        var c = Create();
        c.Rewriter = _rewriter;
        Assert.False(c.Rewriting);

        c.Handle(TriggerAction.StartRecording);
        Assert.True(c.Rewriting);
        c.Handle(TriggerAction.StopAndTranscribe);
        Assert.True(c.Rewriting);

        _queue.RunAll();
        Assert.False(c.Rewriting);

        _selection.Text = null;
        c.Handle(TriggerAction.StartRecording);
        Assert.False(c.Rewriting);
    }

    [Fact]
    public void After_a_rewrite_the_next_dictation_starts_without_a_space()
    {
        _selection.Text = "text";
        _rewriter.Reply = (_, _) => "Umgeschrieben.";
        var c = Create();
        c.Rewriter = _rewriter;
        Dictate(c);

        _selection.Text = null;
        _engine.Reply = _ => "Weiter.";
        Dictate(c);

        Assert.Equal("Umgeschrieben.Weiter.", _injector.Field);
    }

    [Fact]
    public void Start_opens_the_microphone_and_reports_listening()
    {
        var c = Create();

        c.Handle(TriggerAction.StartRecording);

        Assert.Equal(1, _audio.Starts);
        Assert.Equal(DictationStatus.Listening, c.Status);
    }

    [Fact]
    public void Stop_transcribes_on_the_worker_and_inserts_the_text()
    {
        _engine.Reply = _ => "Hallo Welt.";
        var c = Create();
        c.Handle(TriggerAction.StartRecording);

        c.Handle(TriggerAction.StopAndTranscribe);

        Assert.Empty(_injector.Inserted);
        Assert.Equal(DictationStatus.Transcribing, c.Status);

        _queue.RunAll();

        Assert.Same(_audio.Recorded, _engine.Calls.Single());
        Assert.Equal(["Hallo Welt."], _injector.Inserted);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Cancel_discards_the_audio_and_inserts_nothing()
    {
        var c = Create();
        c.Handle(TriggerAction.StartRecording);

        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.Equal(1, _audio.Discards);
        Assert.Empty(_engine.Calls);
        Assert.Empty(_injector.Inserted);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Surrounding_whitespace_is_trimmed()
    {
        _engine.Reply = _ => "  Guten Morgen.  ";
        var c = Create();

        Dictate(c);

        Assert.Equal(["Guten Morgen."], _injector.Inserted);
    }

    [Fact]
    public void Blank_transcription_inserts_nothing()
    {
        _engine.Reply = _ => "   ";
        var c = Create();

        Dictate(c);

        Assert.Empty(_injector.Inserted);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Next_recording_starts_while_the_previous_one_is_still_transcribing()
    {
        var replies = new Queue<string>(["Erster Satz.", "Zweiter Satz."]);
        _engine.Reply = _ => replies.Dequeue();
        var c = Create();

        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);
        c.Handle(TriggerAction.StartRecording);

        Assert.Equal(2, _audio.Starts);
        Assert.Equal(DictationStatus.Listening, c.Status);

        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        // Same window, right after: joined with a space.
        Assert.Equal("Erster Satz. Zweiter Satz.", _injector.Field);
    }

    [Fact]
    public void Recording_while_the_model_loads_is_transcribed_once_it_is_ready()
    {
        var loading = new TaskCompletionSource<ISpeechEngine>();
        _engine.Reply = _ => "Fertig.";
        var c = Create(loading.Task);
        Assert.Equal(DictationStatus.Loading, c.Status);

        c.Handle(TriggerAction.StartRecording);
        Assert.Equal(DictationStatus.Listening, c.Status);
        c.Handle(TriggerAction.StopAndTranscribe);
        Assert.Equal(DictationStatus.Transcribing, c.Status);

        loading.SetResult(_engine);
        _queue.RunAll();

        Assert.Equal(["Fertig."], _injector.Inserted);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Model_load_failure_is_reported_and_presses_do_not_record()
    {
        var loading = new TaskCompletionSource<ISpeechEngine>();
        var c = Create(loading.Task);

        loading.SetException(new FileNotFoundException("model missing"));
        SpinWait.SpinUntil(() => _failures.Count > 0, TimeSpan.FromSeconds(5));

        Assert.Equal(DictationStatus.Error, c.Status);
        Assert.Contains("model missing", Assert.Single(_failures));

        c.Handle(TriggerAction.StartRecording);

        Assert.Equal(0, _audio.Starts);
        Assert.Equal(2, _failures.Count);
    }

    [Fact]
    public void Microphone_failure_is_reported_and_the_stop_is_ignored()
    {
        _audio.StartThrows = new InvalidOperationException("no microphone");
        var c = Create();

        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Contains("no microphone", Assert.Single(_failures));
        Assert.Empty(_engine.Calls);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Transcription_failure_is_reported_and_the_controller_recovers()
    {
        _engine.Reply = _ => throw new InvalidOperationException("decoder crashed");
        var c = Create();

        Dictate(c);

        Assert.Contains("decoder crashed", Assert.Single(_failures));
        Assert.Empty(_injector.Inserted);
        Assert.Equal(DictationStatus.Idle, c.Status);

        _engine.Reply = _ => "Wieder da.";
        Dictate(c);

        Assert.Equal(["Wieder da."], _injector.Inserted);
    }

    [Fact]
    public void Insertion_failure_is_reported()
    {
        _injector.Throws = new InvalidOperationException("clipboard busy");
        var c = Create();

        Dictate(c);

        Assert.Contains("clipboard busy", Assert.Single(_failures));
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Stop_or_cancel_without_a_recording_does_nothing()
    {
        var c = Create();

        c.Handle(TriggerAction.StopAndTranscribe);
        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.Equal(0, _audio.Stops);
        Assert.Equal(0, _audio.Discards);
        Assert.Empty(_engine.Calls);
    }

    [Fact]
    public void Completed_utterance_reports_timings_without_the_text()
    {
        _engine.Reply = _ => "Zwölf Zeichen";
        _audio.Recorded = new float[24_000];
        var c = Create();
        Utterance? reported = null;
        c.Transcribed += u => reported = u;

        Dictate(c);

        Assert.NotNull(reported);
        Assert.Equal(1.5, reported.AudioSeconds, 3);
        Assert.Equal(13, reported.Characters);
    }

    [Fact]
    public void Status_changes_are_announced()
    {
        var c = Create();
        var seen = new List<DictationStatus>();
        c.StatusChanged += () => seen.Add(c.Status);

        Dictate(c);

        Assert.Equal(
            [DictationStatus.Listening, DictationStatus.Transcribing, DictationStatus.Idle],
            seen.Distinct());
    }

    [Fact]
    public void Window_changed_since_the_press_copies_the_text_instead_of_pasting()
    {
        _engine.Reply = _ => "Geheim.";
        _injector.Target = 100;
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);

        _injector.Target = 200; // user switched windows while it was transcribing
        _queue.RunAll();

        Assert.Empty(_injector.Inserted);
        Assert.Equal(["Geheim."], _injector.Copied);
        Assert.Contains(_failures, f => f.Contains("window changed"));
    }

    [Fact]
    public void Same_window_pastes_normally()
    {
        _injector.Target = 100;
        var c = Create();

        Dictate(c);

        Assert.Single(_injector.Inserted);
        Assert.Empty(_injector.Copied);
    }

    [Fact]
    public void Cancel_while_transcribing_drops_the_pending_text()
    {
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);

        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.Empty(_injector.Inserted);
        Assert.Empty(_engine.Calls);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Cancel_drops_only_utterances_from_before_it()
    {
        _engine.Reply = _ => "Neu.";
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);
        c.Handle(TriggerAction.Cancel);

        Dictate(c);

        Assert.Equal(["Neu."], _injector.Inserted);
    }

    [Fact]
    public void Busy_is_true_while_listening_or_transcribing()
    {
        var c = Create();
        Assert.False(c.IsBusy);

        c.Handle(TriggerAction.StartRecording);
        Assert.True(c.IsBusy);

        c.Handle(TriggerAction.StopAndTranscribe);
        Assert.True(c.IsBusy);

        _queue.RunAll();
        Assert.False(c.IsBusy);
    }

    [Fact]
    public void Phrase_is_typed_while_the_button_is_still_held()
    {
        _engine.Reply = s => s.Length == 3 ? "Erster Satz." : "";
        var c = Create();
        c.Handle(TriggerAction.StartRecording);

        _audio.Speak(new float[3]);
        _queue.RunAll();

        // The full stop waits: the sentence may go on after the pause.
        Assert.Equal("Erster Satz", _injector.Field);
        Assert.Equal(DictationStatus.Listening, c.Status);

        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();
        Assert.Equal("Erster Satz.", _injector.Field);
    }

    [Fact]
    public void Later_phrases_and_the_rest_are_separated_by_a_space()
    {
        // Merged transcriptions (other lengths) come back empty here, so each piece stands alone.
        _engine.Reply = s => s.Length switch { 3 => "Eins.", 5 => "Zwei.", 16_000 => "Drei.", _ => "" };
        var c = Create();
        c.Handle(TriggerAction.StartRecording);

        _audio.Speak(new float[3]);
        _audio.Speak(new float[5]);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal("Eins. Zwei. Drei.", _injector.Field);
    }

    [Fact]
    public void Sentence_split_by_a_pause_is_merged_by_the_model()
    {
        _engine.Reply = s => s.Length switch
        {
            3 => "Ich gehe heute.",
            16_000 => "Wenn es nicht regnet.",
            16_003 => "Ich gehe heute, wenn es nicht regnet.", // both pieces together
            _ => "",
        };
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal("Ich gehe heute, wenn es nicht regnet.", _injector.Field);
    }

    [Fact]
    public void Spoken_command_acts_instead_of_being_typed()
    {
        _engine.Reply = s => s.Length switch { 3 => "Hallo.", 5 => "Neue Zeile.", 16_000 => "Welt.", _ => "" };
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        _audio.Speak(new float[5]);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal("Hallo.\nWelt.", _injector.Field);
    }

    [Fact]
    public void Delete_that_presses_backspace_over_the_last_piece()
    {
        _engine.Reply = s => s.Length switch { 3 => "Eins.", 5 => "Falsch.", 16_000 => "Lösch das.", _ => "" };
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        _audio.Speak(new float[5]);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal("Eins.", _injector.Field);
    }

    [Fact]
    public void Delete_word_presses_ctrl_backspace_and_the_next_dictation_starts_fresh()
    {
        _engine.Reply = _ => "Hallo Welt.";
        var c = Create();
        Dictate(c);

        c.DeleteWord();
        _queue.RunAll();
        Assert.Equal("Hallo ", _injector.Field);

        _engine.Reply = _ => "Leute.";
        Dictate(c);
        Assert.Equal("Hallo Leute.", _injector.Field);
    }

    [Fact]
    public void Delete_word_waits_for_text_that_is_still_being_transcribed()
    {
        _engine.Reply = _ => "Hallo Welt.";
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);

        c.DeleteWord();
        _queue.RunAll();

        Assert.Equal("Hallo ", _injector.Field);
    }

    [Fact]
    public void Delete_that_after_delete_word_removes_nothing()
    {
        _engine.Reply = _ => "Eins.";
        var c = Create();
        Dictate(c);
        _engine.Reply = _ => "Zwei.";
        Dictate(c);
        c.DeleteWord();
        _queue.RunAll();

        _engine.Reply = _ => "Lösch das.";
        Dictate(c);

        Assert.Equal("Eins. ", _injector.Field);
    }

    [Fact]
    public void Send_presses_enter_after_text_that_is_still_being_transcribed()
    {
        _engine.Reply = _ => "Bis gleich.";
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);

        c.PressEnter();
        _queue.RunAll();

        Assert.Equal("Bis gleich.\n", _injector.Field);
    }

    [Fact]
    public void After_send_the_next_dictation_starts_without_a_space()
    {
        _engine.Reply = _ => "Erste Nachricht.";
        var c = Create();
        Dictate(c);
        c.PressEnter();
        _queue.RunAll();

        _engine.Reply = _ => "Zweite.";
        Dictate(c);

        Assert.Equal("Erste Nachricht.\nZweite.", _injector.Field);
    }

    [Fact]
    public void Vocabulary_is_applied()
    {
        _engine.Reply = _ => "Wir nutzen open ai.";
        var c = Create();
        c.Replacements = [new Replacement("open ai", "OpenAI")];

        Dictate(c);

        Assert.Equal("Wir nutzen OpenAI.", _injector.Field);
    }

    [Fact]
    public void Filler_words_are_left_in_until_switched_on()
    {
        _engine.Reply = _ => "Wir nutzen, äh, open ai.";
        var c = Create();
        c.Replacements = [new Replacement("open ai", "OpenAI")];

        Dictate(c);

        Assert.Equal("Wir nutzen, äh, OpenAI.", _injector.Field);
    }

    [Fact]
    public void Filler_words_are_removed_before_the_vocabulary()
    {
        _engine.Reply = _ => "Wir nutzen, äh, open ai.";
        var c = Create();
        c.Replacements = [new Replacement("open ai", "OpenAI")];
        c.RemoveFillers = true;

        Dictate(c);

        Assert.Equal("Wir nutzen OpenAI.", _injector.Field);
    }

    [Fact]
    public void A_phrase_of_only_filler_words_types_nothing()
    {
        _engine.Reply = _ => "Ähm.";
        var c = Create();
        c.RemoveFillers = true;

        Dictate(c);

        Assert.Equal("", _injector.Field);
    }

    [Fact]
    public void Filler_words_are_removed_from_a_spoken_rewrite_instruction()
    {
        _selection.Text = "text";
        string? instruction = null;
        _rewriter.Reply = (_, i) => { instruction = i; return "Text."; };
        _engine.Reply = _ => "Uh, make it formal.";
        var c = Create();
        c.Rewriter = _rewriter;
        c.RemoveFillers = true;

        Dictate(c);

        Assert.Equal("Make it formal.", instruction);
    }

    [Fact]
    public void Draft_previews_what_is_being_said()
    {
        _engine.Reply = s => s.Length == 8_000 ? "Ich sage gerade" : "";
        var c = Create();
        var drafts = new List<string>();
        c.Draft += drafts.Add;
        c.Handle(TriggerAction.StartRecording);
        _audio.Pending = new float[8_000];

        c.RequestDraft();
        _queue.RunAll();

        Assert.Equal(["Ich sage gerade"], drafts);
        Assert.Empty(_injector.Inserted);
    }

    [Fact]
    public void No_draft_while_real_text_is_waiting()
    {
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        _audio.Pending = new float[8_000];

        c.RequestDraft();

        _queue.RunAll();
        Assert.Single(_engine.Calls); // only the phrase
    }

    [Fact]
    public void Stale_draft_is_dropped_after_a_phrase_was_cut()
    {
        _engine.Reply = s => s.Length == 8_000 ? "Alt" : "";
        var c = Create();
        var drafts = new List<string>();
        c.Draft += drafts.Add;
        c.Handle(TriggerAction.StartRecording);
        _audio.Pending = new float[8_000];
        c.RequestDraft();

        _audio.Speak(new float[3]); // the draft's audio became a phrase meanwhile
        _queue.RunAll();

        Assert.DoesNotContain("Alt", drafts);
    }

    [Fact]
    public void Draft_is_cleared_when_the_button_is_released()
    {
        var c = Create();
        var drafts = new List<string>();
        c.Draft += drafts.Add;
        c.Handle(TriggerAction.StartRecording);

        c.Handle(TriggerAction.StopAndTranscribe);

        Assert.Equal([""], drafts);
    }

    [Fact]
    public void Blank_phrase_does_not_add_a_space_before_the_next_one()
    {
        var replies = new Queue<string>(["", "Hallo."]);
        _engine.Reply = _ => replies.Dequeue();
        var c = Create();
        c.Handle(TriggerAction.StartRecording);

        _audio.Speak(new float[3]);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal(["Hallo."], _injector.Inserted);
    }

    [Fact]
    public void Dictation_into_another_window_starts_without_a_leading_space()
    {
        _engine.Reply = _ => "Satz.";
        var c = Create();
        Dictate(c);
        _injector.Inserted.Clear();
        _injector.Target = 2;

        Dictate(c);

        Assert.Equal(["Satz."], _injector.Inserted);
    }

    [Fact]
    public void Phrase_outside_a_recording_is_ignored()
    {
        var c = Create();

        _audio.Speak(new float[3]);
        _queue.RunAll();

        Assert.Empty(_engine.Calls);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Cancel_while_held_drops_phrases_not_yet_typed()
    {
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);

        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.Empty(_injector.Inserted);
        Assert.Equal(1, _audio.Discards);
        Assert.Equal(DictationStatus.Idle, c.Status);
    }

    [Fact]
    public void Cancel_while_held_keeps_the_previous_recording()
    {
        var replies = new Queue<string>(["Vorher."]);
        _engine.Reply = _ => replies.Dequeue();
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);
        c.Handle(TriggerAction.StartRecording);

        c.Handle(TriggerAction.Cancel);
        _queue.RunAll();

        Assert.Equal(["Vorher."], _injector.Inserted);
    }

    [Fact]
    public void Window_change_mid_recording_puts_the_rest_on_the_clipboard()
    {
        _engine.Reply = s => s.Length switch { 3 => "Eins.", 5 => "Zwei.", 16_000 => "Drei.", _ => "" };
        _injector.Target = 100;
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        _queue.RunAll();

        _injector.Target = 200;
        _audio.Speak(new float[5]);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();

        Assert.Equal("Eins", _injector.Field);
        Assert.Equal("Zwei. Drei.", _injector.Copied.Last());
        Assert.Single(_failures, f => f.Contains("window changed"));
    }

    [Fact]
    public void Busy_while_phrases_are_still_being_typed()
    {
        var c = Create();
        c.Handle(TriggerAction.StartRecording);
        _audio.Speak(new float[3]);
        c.Handle(TriggerAction.StopAndTranscribe);

        Assert.True(c.IsBusy);
        Assert.Equal(DictationStatus.Transcribing, c.Status);

        _queue.RunAll();
        Assert.False(c.IsBusy);
    }

    private void Dictate(DictationController c)
    {
        c.Handle(TriggerAction.StartRecording);
        c.Handle(TriggerAction.StopAndTranscribe);
        _queue.RunAll();
    }

    private sealed class FakeAudio : IAudioCapture
    {
        public int Starts, Stops, Discards;
        public Exception? StartThrows;
        public float[] Recorded = new float[16_000];

        public void Start()
        {
            if (StartThrows is not null) throw StartThrows;
            Starts++;
        }

        public Recording Stop()
        {
            Stops++;
            return new Recording(Recorded);
        }

        public void Discard() => Discards++;

        public float[] Pending = [];

        public Recording Peek() => new(Pending);

        public event Action<Recording>? Phrase;

        public event Action<float[]>? Captured;

        /// <summary>Simulates audio arriving, for live transcription.</summary>
        public void Capture(float[] block) => Captured?.Invoke(block);

        /// <summary>Simulates the capture reporting a finished phrase while the button is held.</summary>
        public void Speak(float[] phrase, bool? heardVoice = null) => Phrase?.Invoke(new Recording(phrase, heardVoice));
    }

    private sealed class FakeEngine : ISpeechEngine
    {
        public Func<float[], string> Reply = _ => "Text.";
        public readonly List<float[]> Calls = [];
        public string Name => "fake";

        public string Transcribe(float[] samples16kMono)
        {
            Calls.Add(samples16kMono);
            return Reply(samples16kMono);
        }

        public void Dispose() { }
    }

    private sealed class FakeInjector : ITextInjector
    {
        public readonly List<string> Inserted = [];
        public readonly List<string> Copied = [];
        public Exception? Throws;
        public long Target = 1;

        /// <summary>The text field as the target app would show it.</summary>
        public string Field = "";

        public long CurrentTarget() => Target;

        public void CopyToClipboard(string text) => Copied.Add(text);

        public void Insert(string text)
        {
            if (Throws is not null) throw Throws;
            Inserted.Add(text);
            Field += text;
        }

        public void DeleteBack(int count) => Field = Field[..Math.Max(0, Field.Length - count)];

        /// <summary>Ctrl+Backspace as most editors do it: the last word goes, the space before it stays.</summary>
        public void DeleteWord() => Field = System.Text.RegularExpressions.Regex.Replace(Field, @"\S+\s*$", "");

        public void PressEnter() => Field += "\n";
    }

    private sealed class FakeSelection : ISelectionReader
    {
        public string? Text;
        public int Reads;

        public string? SelectedText()
        {
            Reads++;
            return Text;
        }
    }

    private sealed class FakeRewriter : IRewriter
    {
        public Func<string, string, string> Reply = (_, _) => "Rewritten.";
        public readonly List<(string Selection, string Instruction)> Calls = [];
        public Exception? Throws;

        public string Rewrite(string selection, string instruction)
        {
            Calls.Add((selection, instruction));
            if (Throws is not null) throw Throws;
            return Reply(selection, instruction);
        }
    }

    /// <summary>Holds posted jobs until the test runs them, so tests control "later".</summary>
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
