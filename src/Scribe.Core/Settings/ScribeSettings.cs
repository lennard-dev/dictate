using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scribe.Core.Settings;

/// <summary>User settings. Immutable: change with <c>with</c> and save the new value.</summary>
public sealed record ScribeSettings
{
    /// <summary>The button that starts dictation.</summary>
    public TriggerBinding Trigger { get; init; } = TriggerBinding.Mouse4;

    /// <summary>A button that presses Ctrl+Backspace (delete the word before the cursor); null = off.</summary>
    public TriggerBinding? DeleteWordButton { get; init; }

    /// <summary>A button that presses Enter once the dictation is typed (send a message); null = off.</summary>
    public TriggerBinding? SendButton { get; init; }

    /// <summary>
    /// Type each phrase after a short pause while the button is still held. Off by default: typed on
    /// release, the model hears whole sentences and puts full stops in the right places. Without
    /// effect while <see cref="TranscribeOnline"/> or <see cref="CleanUp"/> is on.
    /// </summary>
    public bool TypeWhileSpeaking { get; init; }

    /// <summary>Transcribe online with Deepgram (needs a saved key); the local model is the fallback.</summary>
    public bool TranscribeOnline { get; init; }

    /// <summary>Let Claude remove repeats, fillers and self-corrections (needs a saved key).</summary>
    public bool CleanUp { get; init; }

    /// <summary>WASAPI endpoint id of the microphone; null = the Windows default.</summary>
    public string? MicrophoneId { get; init; }

    /// <summary>Show the small "Listening" pill while recording and transcribing.</summary>
    public bool ShowIndicator { get; init; } = true;

    /// <summary>Play a quiet sound when recording starts and stops.</summary>
    public bool SoundCues { get; init; } = true;

    /// <summary>Leave out hesitation sounds such as "uh", "um", "äh" and "ähm".</summary>
    public bool RemoveFillers { get; init; } = true;

    /// <summary>Words the model gets wrong, one rule per line: "wrong = right". See <see cref="Vocabulary"/>.</summary>
    public string Vocabulary { get; init; } = "";

    /// <summary>Replaces anything out of range with a usable value.</summary>
    public ScribeSettings Sanitized()
    {
        var trigger = Trigger is not null && TriggerBinding.Validate(Trigger) is null ? Trigger : TriggerBinding.Mouse4;
        var delete = Usable(DeleteWordButton, trigger);
        return this with
        {
            Trigger = trigger,
            DeleteWordButton = delete,
            SendButton = Usable(SendButton, trigger, delete),
            MicrophoneId = string.IsNullOrWhiteSpace(MicrophoneId) ? null : MicrophoneId,
            Vocabulary = Vocabulary ?? "",
        };
    }

    /// <summary>An extra button, or null when it is unusable or already taken by one of <paramref name="taken"/>.</summary>
    private static TriggerBinding? Usable(TriggerBinding? button, params TriggerBinding?[] taken) =>
        button is not null && TriggerBinding.Validate(button) is null && !taken.Contains(button) ? button : null;
}

/// <summary>Reads the vocabulary rules: "wrong = right" (or "->"), one per line; "#" starts a comment.</summary>
public static class Vocabulary
{
    public const int MaxRules = 500;

    public static List<Scribe.Core.Pipeline.Replacement> Parse(string? text)
    {
        var rules = new List<Scribe.Core.Pipeline.Replacement>();
        foreach (string raw in (text ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            int arrow = line.IndexOf("->", StringComparison.Ordinal);
            int equals = line.IndexOf('=');
            int at = arrow >= 0 && (equals < 0 || arrow < equals) ? arrow : equals;
            if (at < 0) continue;
            int width = at == arrow ? 2 : 1;

            string from = line[..at].Trim();
            string to = line[(at + width)..].Trim();
            if (from.Length == 0) continue;

            rules.Add(new Scribe.Core.Pipeline.Replacement(from, to));
            if (rules.Count == MaxRules) break;
        }
        return rules;
    }
}

public static class Hints
{
    /// <summary>
    /// The right-hand sides of the vocabulary rules, as words a recogniser should listen for: the ones
    /// with the most rules (so the most often misheard) first, each once.
    /// </summary>
    public static List<string> From(IEnumerable<Scribe.Core.Pipeline.Replacement> rules) =>
        rules.Select(r => r.To.Trim())
            .Where(to => to.Count(char.IsLetter) >= 3)
            .GroupBy(to => to, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g => g.First())
            .ToList();
}

public static class SettingsJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Reads settings; anything unreadable gives the defaults, never an exception.</summary>
    public static ScribeSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ScribeSettings();
        try
        {
            return (JsonSerializer.Deserialize<ScribeSettings>(json, Options) ?? new ScribeSettings()).Sanitized();
        }
        catch (JsonException)
        {
            return new ScribeSettings();
        }
    }

    public static string Serialize(ScribeSettings settings) => JsonSerializer.Serialize(settings, Options);
}

public static class SettingsStore
{
    public static ScribeSettings Load(string path)
    {
        try
        {
            return SettingsJson.Parse(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ScribeSettings();
        }
    }

    /// <summary>Writes to a temporary file first, so a crash never leaves half a file.</summary>
    public static void Save(string path, ScribeSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, SettingsJson.Serialize(settings));
        File.Move(temp, path, overwrite: true);
    }
}
