using System.Text;
using System.Text.RegularExpressions;

namespace Scribe.Core.Pipeline;

/// <summary>
/// The spoken commands: line breaks, punctuation marks and "delete that", German and English.
/// <see cref="TextComposer"/> acts on a piece that is only a command; <see cref="Apply"/> handles
/// commands that stand as their own sentence inside a whole dictation.
/// </summary>
public static class SpokenCommands
{
    internal static readonly Dictionary<string, string> Breaks = new()
    {
        ["neue zeile"] = "\n", ["nächste zeile"] = "\n", ["new line"] = "\n", ["next line"] = "\n",
        ["neuer absatz"] = "\n\n", ["neuer paragraph"] = "\n\n", ["new paragraph"] = "\n\n",
    };

    internal static readonly Dictionary<string, string> Marks = new()
    {
        ["punkt"] = ".", ["period"] = ".", ["full stop"] = ".",
        ["komma"] = ",", ["comma"] = ",", ["coma"] = ",", ["commer"] = ",",
        ["fragezeichen"] = "?", ["question mark"] = "?",
        ["ausrufezeichen"] = "!", ["exclamation mark"] = "!",
        ["doppelpunkt"] = ":", ["colon"] = ":",
    };

    internal static readonly HashSet<string> Deletes =
        ["lösch das", "lösche das", "das löschen", "delete that", "scratch that"];

    // A sentence with its closing marks; a comma only separates where a line break command follows or precedes.
    private static readonly Regex Sentence = new(@"(?:[^.!?…]|[.!?…]+(?=\S))+[.!?…]*", RegexOptions.CultureInvariant);

    private static readonly Regex BreakBetweenCommas = new(
        $@",\s*(?<c>{string.Join('|', Breaks.Keys.Select(Regex.Escape))})\s*,\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when the text is nothing but a command.</summary>
    public static bool IsCommand(string text)
    {
        string command = Normalize(text);
        return Deletes.Contains(command) || Marks.ContainsKey(command) || Breaks.ContainsKey(command);
    }

    /// <summary>Whether a line break command occurs anywhere in the text, also in the middle of a sentence.</summary>
    public static bool MentionsBreak(string text)
    {
        string words = Normalize(text);
        return Breaks.Keys.Any(words.Contains);
    }

    /// <summary>
    /// Carries out commands inside a longer text. A text that is only a command is returned as it is:
    /// it acts on what was typed before.
    /// </summary>
    public static string Apply(string text)
    {
        if (text.Length == 0 || IsCommand(text)) return text;
        text = BreakBetweenCommas.Replace(text, m => Breaks[m.Groups["c"].Value.ToLowerInvariant()]);

        var sentences = Sentence.Matches(text).Select(m => m.Value).ToList();
        if (!sentences.Any(IsCommand)) return text;

        // Where each kept sentence starts, so "delete that" can take the last one back.
        var result = new StringBuilder();
        var starts = new Stack<int>();
        foreach (string sentence in sentences)
        {
            string command = Normalize(sentence);
            if (Deletes.Contains(command))
            {
                result.Length = starts.TryPop(out int start) ? start : 0;
            }
            else if (Marks.TryGetValue(command, out string? mark))
            {
                while (result.Length > 0 && ".!?…,:; ".Contains(result[^1])) result.Length--;
                result.Append(mark);
            }
            else if (Breaks.TryGetValue(command, out string? lineBreak))
            {
                result.Append(lineBreak);
            }
            else
            {
                starts.Push(result.Length);
                string words = sentence.Trim();
                if (result.Length > 0 && result[^1] != '\n') result.Append(' ');
                result.Append(words);
            }
        }
        return result.ToString();
    }

    /// <summary>Lowercase words separated by single spaces, without punctuation.</summary>
    internal static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool space = false;
        foreach (char ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (space && sb.Length > 0) sb.Append(' ');
                sb.Append(ch);
                space = false;
            }
            else if (char.IsWhiteSpace(ch))
            {
                space = true;
            }
        }
        return sb.ToString();
    }
}
