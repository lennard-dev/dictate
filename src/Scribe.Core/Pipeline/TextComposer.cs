using System.Text;
using System.Text.RegularExpressions;

namespace Scribe.Core.Pipeline;

/// <summary>One change to the text field: delete characters before the cursor, then type.</summary>
public sealed record TextEdit(string Insert, int DeleteBack = 0);

/// <summary>A word or phrase the speech model gets wrong, and how to write it.</summary>
public sealed record Replacement(string From, string To);

/// <summary>
/// Turns transcribed pieces into edits of the text field:
/// - pieces of one press are joined with a space, and so is a dictation into the same window
///   within a minute of the last one;
/// - the full stop at the end of a phrase is held back until the next piece shows whether the
///   sentence goes on (the caller can then <see cref="Continue"/> with a merged transcription);
/// - a piece that is only a spoken command ("neue Zeile", "Komma", "lösch das") acts instead of being typed;
/// - the user's vocabulary replaces words the model gets wrong.
/// Keeps no text beyond what "lösch das" needs: the lengths of the last pieces.
/// Not thread-safe: called from the transcriber thread only.
/// </summary>
public sealed class TextComposer
{
    private static readonly TimeSpan JoinWindow = TimeSpan.FromSeconds(60);
    private const int UndoDepth = 20;

    private static readonly Dictionary<string, string> Inserts = new()
    {
        ["neue zeile"] = "\n", ["nächste zeile"] = "\n", ["new line"] = "\n", ["next line"] = "\n",
        ["neuer absatz"] = "\n\n", ["neuer paragraph"] = "\n\n", ["new paragraph"] = "\n\n",
    };

    private static readonly Dictionary<string, string> Marks = new()
    {
        ["punkt"] = ".", ["period"] = ".", ["full stop"] = ".",
        ["komma"] = ",", ["comma"] = ",", ["coma"] = ",", ["commer"] = ",",
        ["fragezeichen"] = "?", ["question mark"] = "?",
        ["ausrufezeichen"] = "!", ["exclamation mark"] = "!",
        ["doppelpunkt"] = ":", ["colon"] = ":",
    };

    // Words that start a sentence with a capital only because the model thought a sentence starts:
    // after a spoken comma they continue in lower case. Nouns and names are never on this list.
    private static readonly HashSet<string> SmallWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "und", "oder", "aber", "denn", "dass", "weil", "wenn", "als", "ob", "damit", "sondern", "also", "dann",
        "der", "die", "das", "ein", "eine", "es", "er", "sie", "wir", "ihr", "man", "ich", "du", "wie", "was",
        "and", "or", "but", "so", "because", "if", "when", "that", "which", "who", "the", "a", "an", "it",
        "we", "you", "he", "she", "they", "then", "as", "while",
    };

    private static readonly HashSet<string> Deletes =
        ["lösch das", "lösche das", "das löschen", "delete that", "scratch that"];

    private readonly Func<long> _nowMs;
    // Typed pieces, newest last: their length and the character before them, for "lösch das".
    private readonly List<(int Length, char Before)> _pieces = [];
    private IReadOnlyList<Replacement> _replacements = [];
    private List<(Regex Pattern, string To)> _patterns = [];

    private long _target;
    private long _lastTarget;
    private long _lastMs;
    private char _lastChar;
    private bool _heldPeriod;

    public TextComposer(Func<long> nowMs)
    {
        _nowMs = nowMs;
    }

    /// <summary>The user's vocabulary, applied to every typed piece.</summary>
    public IReadOnlyList<Replacement> Replacements
    {
        get => _replacements;
        set
        {
            _replacements = value;
            _patterns = value
                .Where(r => !string.IsNullOrWhiteSpace(r.From))
                .Select(r => (new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(r.From.Trim())}(?![\p{{L}}\p{{N}}])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), r.To))
                .ToList();
        }
    }

    /// <summary>
    /// The words of the last piece when its full stop is held back: transcribe that piece's audio
    /// together with the next one and pass the new part to <see cref="Continue"/>. Null otherwise.
    /// </summary>
    public string? HeldText { get; private set; }

    public void BeginTake(long target)
    {
        _target = target;
        _heldPeriod = false;
        HeldText = null;

        bool sameField = target != 0 && target == _lastTarget &&
                         _nowMs() - _lastMs <= (long)JoinWindow.TotalMilliseconds;
        if (!sameField)
        {
            _lastChar = '\0';
            _pieces.Clear();
        }
    }

    /// <summary>
    /// The user changed the text by hand (the delete-word button): what was typed before is no longer
    /// known. The next piece gets no joining space, "lösch das" cannot reach older text, and a held
    /// full stop is dropped.
    /// </summary>
    public void Forget()
    {
        _pieces.Clear();
        _lastChar = '\0';
        _lastTarget = 0;
        _heldPeriod = false;
        HeldText = null;
    }

    /// <summary>A newly transcribed piece. <paramref name="last"/>: the button was released, nothing follows.</summary>
    public IReadOnlyList<TextEdit> Piece(string text, bool last)
    {
        text = text.Trim();
        string command = Normalize(text);

        if (Deletes.Contains(command))
            return DeleteLast();

        var edits = new List<TextEdit>();
        if (Marks.TryGetValue(command, out string? mark))
        {
            // Replaces a held full stop; belongs to the piece before.
            _heldPeriod = false;
            HeldText = null;
            Type(edits, mark, newPiece: false);
            return edits;
        }

        if (Inserts.TryGetValue(command, out string? breakText))
        {
            FlushHeldPeriod(edits);
            Type(edits, breakText, newPiece: true);
            return Finish(edits, last);
        }

        if (text.Length == 0)
            return Finish(edits, last);

        FlushHeldPeriod(edits);
        string piece = Replace(text);
        if (_lastChar is ',' or ';' or ':') piece = LowerSmallFirstWord(piece);
        bool space = _lastChar != '\0' && !char.IsWhiteSpace(_lastChar) && !StartsWithPunctuation(piece);
        TypeHoldingPeriod(edits, (space ? " " : "") + piece, last);
        return edits;
    }

    /// <summary>
    /// The next piece, as the part of a merged transcription that comes after <see cref="HeldText"/>.
    /// It starts with the punctuation or space the model chose there.
    /// </summary>
    public IReadOnlyList<TextEdit> Continue(string remainder, bool last)
    {
        var edits = new List<TextEdit>();
        _heldPeriod = false;
        HeldText = null;
        TypeHoldingPeriod(edits, Replace(remainder.TrimEnd()), last);
        return edits;
    }

    /// <summary>True when the piece is a spoken command, which must not be merged with the text before it.</summary>
    public static bool IsCommand(string text)
    {
        string command = Normalize(text);
        return Deletes.Contains(command) || Marks.ContainsKey(command) || Inserts.ContainsKey(command);
    }

    private IReadOnlyList<TextEdit> Finish(List<TextEdit> edits, bool last)
    {
        if (last) FlushHeldPeriod(edits);
        return edits;
    }

    private void TypeHoldingPeriod(List<TextEdit> edits, string text, bool last)
    {
        if (!last && text.EndsWith('.') && !text.EndsWith("..", StringComparison.Ordinal))
        {
            Type(edits, text[..^1], newPiece: true);
            _heldPeriod = true;
            HeldText = text[..^1].TrimStart(' ', ',', '.', ';', ':', '!', '?');
            return;
        }
        Type(edits, text, newPiece: true);
    }

    private void FlushHeldPeriod(List<TextEdit> edits)
    {
        if (!_heldPeriod) return;
        _heldPeriod = false;
        HeldText = null;
        Type(edits, ".", newPiece: false);
    }

    private IReadOnlyList<TextEdit> DeleteLast()
    {
        _heldPeriod = false;
        HeldText = null;
        if (_pieces.Count == 0 || _target == 0 || _target != _lastTarget)
            return [];

        var (length, before) = _pieces[^1];
        _pieces.RemoveAt(_pieces.Count - 1);
        _lastMs = _nowMs();
        _lastChar = before;
        return [new TextEdit("", length)];
    }

    private void Type(List<TextEdit> edits, string text, bool newPiece)
    {
        if (text.Length == 0) return;
        edits.Add(new TextEdit(text));

        if (newPiece || _pieces.Count == 0)
        {
            _pieces.Add((text.Length, _lastChar));
            if (_pieces.Count > UndoDepth) _pieces.RemoveAt(0);
        }
        else
        {
            _pieces[^1] = (_pieces[^1].Length + text.Length, _pieces[^1].Before);
        }

        _lastChar = text[^1];
        _lastTarget = _target;
        _lastMs = _nowMs();
    }

    /// <summary>Applies the vocabulary to text that is only shown, such as a draft.</summary>
    public string ApplyVocabulary(string text) => Replace(text);

    private string Replace(string text)
    {
        if (_patterns.Count == 0) return text;
        foreach (var (pattern, to) in _patterns)
            text = pattern.Replace(text, to);
        // A rule that removes a word ("ähm =") leaves double spaces or a space before a comma.
        text = Regex.Replace(text, " {2,}", " ");
        return Regex.Replace(text, @" ([,.!?;:])", "$1");
    }

    private static string LowerSmallFirstWord(string text)
    {
        int end = 0;
        while (end < text.Length && char.IsLetter(text[end])) end++;
        return end > 0 && SmallWords.Contains(text[..end])
            ? char.ToLowerInvariant(text[0]) + text[1..]
            : text;
    }

    private static bool StartsWithPunctuation(string text) =>
        text.Length > 0 && ",.;:!?)]}".Contains(text[0]);

    private static string Normalize(string text)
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

/// <summary>Finds what a merged transcription adds after words that were already typed.</summary>
public static class TextMerge
{
    /// <summary>
    /// <paramref name="combined"/> must start with the words of <paramref name="typed"/> (ignoring case
    /// and punctuation). The remainder starts right after the last of those words, so it carries the
    /// punctuation the model put there. False when the words differ or nothing new follows.
    /// </summary>
    public static bool TryRemainder(string typed, string combined, out string remainder)
    {
        remainder = "";
        var typedWords = Words(typed).Select(w => w.Key).ToList();
        var combinedWords = Words(combined).ToList();
        if (typedWords.Count == 0 || combinedWords.Count < typedWords.Count) return false;

        for (int i = 0; i < typedWords.Count; i++)
        {
            if (typedWords[i] != combinedWords[i].Key) return false;
        }

        int end = combinedWords[typedWords.Count - 1].End;
        remainder = combined[end..].TrimEnd();
        return remainder.Any(char.IsLetterOrDigit);
    }

    /// <summary>Words as (lowercase letters and digits, index after the last letter or digit).</summary>
    private static IEnumerable<(string Key, int End)> Words(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            if (i == start) yield break;

            var key = new StringBuilder();
            int end = -1;
            for (int j = start; j < i; j++)
            {
                if (char.IsLetterOrDigit(text[j]))
                {
                    key.Append(char.ToLowerInvariant(text[j]));
                    end = j + 1;
                }
            }
            if (end > 0) yield return (key.ToString(), end);
        }
    }
}
