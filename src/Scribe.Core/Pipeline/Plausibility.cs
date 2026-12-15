using System.Text;

namespace Scribe.Core.Pipeline;

/// <summary>Catches text a model made up instead of writing down what was said.</summary>
public static class Plausibility
{
    private const int MaxInventedWords = 2;

    /// <summary>
    /// Parakeet writes "Yeah.", "Okay." or "Thank you." for recordings without speech. True for such a
    /// short text when no voice was heard. Longer text is kept: the detector can miss a quiet speaker.
    /// </summary>
    public static bool IsInvented(string text, bool? heardVoice) =>
        heardVoice == false && Words(text).Count <= MaxInventedWords;

    /// <summary>
    /// Whether <paramref name="cleaned"/> is a cleaned-up <paramref name="spoken"/>: not empty, not
    /// longer, not a small rest of it, and made mostly of the words that were said. An answer to a
    /// dictated question fails this.
    /// </summary>
    public static bool IsCleanedVersion(string spoken, string cleaned)
    {
        var said = Words(spoken);
        var kept = Words(cleaned);
        if (kept.Count == 0 || kept.Count > said.Count * 5 / 4 + 3) return false;
        if (said.Count >= 20 && kept.Count < said.Count / 4) return false;
        var known = said.ToHashSet();
        return kept.Count(known.Contains) * 5 >= kept.Count * 3;
    }

    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (char ch in text + " ")
        {
            if (char.IsLetterOrDigit(ch))
            {
                word.Append(char.ToLowerInvariant(ch));
            }
            else if (word.Length > 0 && ch is not ('\'' or '’'))
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }
        return words;
    }
}
