using System.Text.RegularExpressions;

namespace Scribe.Core.Pipeline;

/// <summary>
/// Removes hesitation sounds ("uh", "um", "äh", "ähm", "hmm", "erm") that the speech model writes out,
/// together with the commas it puts around them. Only sounds that are never real words count:
/// "um" is also a German word ("um 10 Uhr"), so it only counts before a comma or the end of a
/// sentence, and words like "like" or "also" are left alone.
/// </summary>
public static class FillerWords
{
    private const char CapitalMark = '\u0001';

    private static readonly Regex Filler = new(
        @"(?<lead>\s*,)?\s*" +
        @"(?<![\p{L}\p{N}'’-])(?<f>u+h+m*|u+m{2,}|e+r+m+|ä+h+m*|ö+h+m*|h+m+|m+h+m+|um(?=\s*(?:[,.!?…]|$)))(?![\p{L}\p{N}'’-])" +
        @"(?<trail>\s*[,.!?…])?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Remove(string text)
    {
        if (!Filler.IsMatch(text)) return text;

        string result = Filler.Replace(text, m =>
        {
            int before = m.Index - 1;
            while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
            bool sentenceStart = before < 0 || ".!?…".Contains(text[before]);
            if (sentenceStart)
                // "Uh, so we start." -> "So we start.": drop the filler with its punctuation and
                // capitalise the next word if the filler carried the capital.
                return char.IsUpper(m.Groups["f"].Value[0]) ? " " + CapitalMark : " ";
            string trail = m.Groups["trail"].Value.Trim();
            // "there, um." -> "there."; "go, um, there" -> "go there".
            return trail is "" or "," ? " " : trail;
        });

        result = Regex.Replace(result, $@"{CapitalMark}(\s*)(\p{{Ll}})",
            m => m.Groups[1].Value + char.ToUpperInvariant(m.Groups[2].Value[0]));
        result = result.Replace(CapitalMark.ToString(), "");
        result = Regex.Replace(result, " {2,}", " ");
        result = Regex.Replace(result, @" ([,.!?;:…])", "$1").Trim();
        return result.Any(char.IsLetterOrDigit) ? result : "";
    }
}
