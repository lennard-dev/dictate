using Scribe.Core.Pipeline;
using Scribe.Core.Settings;

namespace Scribe.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void Defaults_are_mouse_4_and_everything_on_this_computer()
    {
        var s = new ScribeSettings();

        Assert.Equal(TriggerBinding.Mouse4, s.Trigger);
        Assert.False(s.TypeWhileSpeaking);
        Assert.False(s.TranscribeOnline);
        Assert.False(s.CleanUp);
        Assert.Null(s.MicrophoneId);
        Assert.True(s.ShowIndicator);
        Assert.True(s.SoundCues);
        Assert.True(s.RemoveFillers);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    public void Unreadable_json_gives_defaults(string? json)
    {
        Assert.Equal(new ScribeSettings(), SettingsJson.Parse(json));
    }

    [Fact]
    public void Round_trip_keeps_every_value()
    {
        var s = new ScribeSettings
        {
            Trigger = TriggerBinding.Key(0x7C), // F13
            TypeWhileSpeaking = true,
            TranscribeOnline = true,
            CleanUp = true,
            MicrophoneId = "{0.0.1.00000000}.{abc}",
            ShowIndicator = false,
            SoundCues = false,
            RemoveFillers = false,
        };

        Assert.Equal(s, SettingsJson.Parse(SettingsJson.Serialize(s)));
    }

    [Fact]
    public void Missing_fields_keep_their_defaults()
    {
        var s = SettingsJson.Parse("""{ "showIndicator": false }""");

        Assert.False(s.ShowIndicator);
        Assert.False(s.TypeWhileSpeaking);
        Assert.True(s.SoundCues);
        Assert.True(s.RemoveFillers);
        Assert.Equal(TriggerBinding.Mouse4, s.Trigger);
    }

    [Fact]
    public void Hold_time_from_older_versions_is_ignored()
    {
        // 0.2 stored a tap/hold threshold. Push-to-talk no longer needs it.
        var s = SettingsJson.Parse("""{ "holdThresholdMs": 450, "trigger": { "kind": "Mouse", "code": 3 } }""");

        Assert.Equal(TriggerBinding.MiddleMouse, s.Trigger);
    }

    [Fact]
    public void A_forbidden_trigger_in_the_file_falls_back_to_mouse_4()
    {
        // Escape is reserved for cancelling.
        var s = SettingsJson.Parse("""{ "trigger": { "kind": "Key", "code": 27 } }""");

        Assert.Equal(TriggerBinding.Mouse4, s.Trigger);
    }

    [Fact]
    public void Delete_word_button_is_off_by_default_and_survives_a_round_trip()
    {
        Assert.Null(new ScribeSettings().DeleteWordButton);

        var s = new ScribeSettings { DeleteWordButton = TriggerBinding.Mouse5 };

        Assert.Equal(s, SettingsJson.Parse(SettingsJson.Serialize(s)));
    }

    [Fact]
    public void Delete_word_button_on_the_dictation_button_is_turned_off()
    {
        var s = SettingsJson.Parse("""{ "trigger": { "kind": "Mouse", "code": 2 }, "deleteWordButton": { "kind": "Mouse", "code": 2 } }""");

        Assert.Equal(TriggerBinding.Mouse5, s.Trigger);
        Assert.Null(s.DeleteWordButton);
    }

    [Fact]
    public void A_forbidden_delete_word_button_is_turned_off()
    {
        var s = SettingsJson.Parse("""{ "deleteWordButton": { "kind": "Key", "code": 65 } }""");

        Assert.Null(s.DeleteWordButton);
    }

    [Fact]
    public void Send_button_is_off_by_default_and_survives_a_round_trip()
    {
        Assert.Null(new ScribeSettings().SendButton);

        var s = new ScribeSettings { SendButton = TriggerBinding.Key(0xA9) }; // Browser Stop

        Assert.Equal(s, SettingsJson.Parse(SettingsJson.Serialize(s)));
    }

    [Theory]
    [InlineData(1)] // the dictation button (Mouse 4)
    [InlineData(2)] // the delete-word button (Mouse 5)
    public void Send_button_on_another_buttons_place_is_turned_off(int code)
    {
        var s = SettingsJson.Parse($$"""
            { "trigger": { "kind": "Mouse", "code": 1 }, "deleteWordButton": { "kind": "Mouse", "code": 2 },
              "sendButton": { "kind": "Mouse", "code": {{code}} } }
            """);

        Assert.Equal(TriggerBinding.Mouse5, s.DeleteWordButton);
        Assert.Null(s.SendButton);
    }

    [Fact]
    public void Blank_microphone_id_means_windows_default()
    {
        var s = SettingsJson.Parse("""{ "microphoneId": "  " }""");

        Assert.Null(s.MicrophoneId);
    }

    [Theory]
    [InlineData(1)] // Mouse 4
    [InlineData(2)] // Mouse 5
    [InlineData(3)] // middle button
    public void Side_and_middle_mouse_buttons_are_allowed(int button)
    {
        Assert.Null(TriggerBinding.Validate(new TriggerBinding(TriggerKind.Mouse, button)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Unknown_mouse_buttons_are_refused(int button)
    {
        Assert.NotNull(TriggerBinding.Validate(new TriggerBinding(TriggerKind.Mouse, button)));
    }

    [Theory]
    [InlineData(0x7C)] // F13
    [InlineData(0xA3)] // Right Ctrl
    [InlineData(0xA5)] // Right Alt
    [InlineData(0x14)] // Caps Lock
    [InlineData(0x91)] // Scroll Lock
    [InlineData(0x13)] // Pause
    public void Keys_you_do_not_type_with_are_allowed(int vk)
    {
        Assert.Null(TriggerBinding.Validate(TriggerBinding.Key(vk)));
    }

    [Theory]
    [InlineData(0x1B)] // Escape cancels
    [InlineData(0x41)] // A
    [InlineData(0x35)] // 5
    [InlineData(0x20)] // Space
    [InlineData(0x0D)] // Enter
    [InlineData(0x08)] // Backspace
    [InlineData(0x09)] // Tab
    [InlineData(0xBE)] // period
    [InlineData(0x01)] // left mouse button as a key code
    [InlineData(0x11)] // generic Ctrl: hooks report left/right only
    [InlineData(0)]
    [InlineData(300)]
    public void Typing_keys_escape_and_invalid_codes_are_refused(int vk)
    {
        Assert.NotNull(TriggerBinding.Validate(TriggerBinding.Key(vk)));
    }

    [Fact]
    public void Store_saves_and_loads_through_a_file()
    {
        string dir = Path.Combine(Path.GetTempPath(), "scribe-tests-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var s = new ScribeSettings { TypeWhileSpeaking = false, Trigger = TriggerBinding.MiddleMouse };

            SettingsStore.Save(path, s);

            Assert.Equal(s, SettingsStore.Load(path));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Store_gives_defaults_when_the_file_is_missing()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json");

        Assert.Equal(new ScribeSettings(), SettingsStore.Load(path));
    }
}

public class VocabularyTests
{
    [Fact]
    public void One_rule_per_line_with_an_equals_sign()
    {
        var rules = Vocabulary.Parse("open ai = OpenAI\n  scribe=Scribe  \r\nkubernetes -> Kubernetes");

        Assert.Equal(
            [new("open ai", "OpenAI"), new("scribe", "Scribe"), new("kubernetes", "Kubernetes")],
            rules);
    }

    [Theory]
    [InlineData("")]
    [InlineData("just words")]
    [InlineData(" = nothing on the left")]
    [InlineData("# comment = ignored")]
    public void Lines_without_a_rule_are_skipped(string text)
    {
        Assert.Empty(Vocabulary.Parse(text));
    }

    [Fact]
    public void Empty_right_side_deletes_the_word()
    {
        Assert.Equal([new("ähm", "")], Vocabulary.Parse("ähm ="));
    }

    [Fact]
    public void Vocabulary_survives_a_round_trip()
    {
        var s = new ScribeSettings { Vocabulary = "open ai = OpenAI" };

        Assert.Equal(s, SettingsJson.Parse(SettingsJson.Serialize(s)));
    }

    [Fact]
    public void Hints_are_the_corrected_words_most_corrected_first()
    {
        var rules = Vocabulary.Parse("para = Paréa\nopen ai = OpenAI\nopen a i = OpenAI\nlike =\nc s = CS");

        Assert.Equal(["OpenAI", "Paréa"], Hints.From(rules));
    }
}
