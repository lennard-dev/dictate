using Scribe.Core.Pipeline;

namespace Scribe.Core.Tests;

public class TextComposerTests
{
    private long _now = 1_000_000;
    private TextComposer Create() => new(() => _now);

    /// <summary>Applies edits to a simulated text field, like the target app would.</summary>
    private static string Apply(string field, IEnumerable<TextEdit> edits)
    {
        foreach (var edit in edits)
        {
            if (edit.DeleteBack > 0) field = field[..Math.Max(0, field.Length - edit.DeleteBack)];
            field += edit.Insert;
        }
        return field;
    }

    private string Take(TextComposer c, long target, params string[] pieces)
    {
        string field = "";
        c.BeginTake(target);
        for (int i = 0; i < pieces.Length; i++)
            field = Apply(field, c.Piece(pieces[i], last: i == pieces.Length - 1));
        return field;
    }

    [Fact]
    public void Single_piece_is_typed_as_is()
    {
        Assert.Equal("Hallo Welt.", Take(Create(), 1, "Hallo Welt."));
    }

    [Fact]
    public void Pieces_of_one_press_are_joined_with_a_space()
    {
        Assert.Equal("Eins. Zwei. Drei.", Take(Create(), 1, "Eins.", "Zwei.", "Drei."));
    }

    [Fact]
    public void Full_stop_of_a_phrase_waits_for_what_comes_next()
    {
        var c = Create();
        c.BeginTake(1);

        var edits = c.Piece("Ich gehe heute.", last: false);

        Assert.Equal("Ich gehe heute", Apply("", edits));
        Assert.Equal("Ich gehe heute", c.HeldText);
    }

    [Fact]
    public void Held_full_stop_is_typed_on_release_when_nothing_follows()
    {
        Assert.Equal("Ich gehe heute.", Take(Create(), 1, "Ich gehe heute.", ""));
    }

    [Fact]
    public void Continuation_replaces_the_held_full_stop()
    {
        var c = Create();
        c.BeginTake(1);
        string field = Apply("", c.Piece("Ich gehe heute.", last: false));

        field = Apply(field, c.Continue(", wenn es nicht regnet.", last: true));

        Assert.Equal("Ich gehe heute, wenn es nicht regnet.", field);
        Assert.Null(c.HeldText);
    }

    [Fact]
    public void Continuation_can_keep_the_full_stop_when_the_model_wants_one()
    {
        var c = Create();
        c.BeginTake(1);
        string field = Apply("", c.Piece("Fertig.", last: false));

        field = Apply(field, c.Continue(". Nächstes Thema.", last: true));

        Assert.Equal("Fertig. Nächstes Thema.", field);
    }

    [Fact]
    public void Question_marks_are_not_held()
    {
        var c = Create();
        c.BeginTake(1);

        Assert.Equal("Wie geht's?", Apply("", c.Piece("Wie geht's?", last: false)));
        Assert.Null(c.HeldText);
    }

    [Fact]
    public void Next_dictation_into_the_same_window_soon_after_gets_a_space()
    {
        var c = Create();
        string field = Take(c, 1, "Erster Satz.");
        _now += 20_000;

        field += Take(c, 1, "Zweiter Satz.");

        Assert.Equal("Erster Satz. Zweiter Satz.", field);
    }

    [Fact]
    public void Dictation_into_another_window_gets_no_leading_space()
    {
        var c = Create();
        Take(c, 1, "Erster Satz.");

        Assert.Equal("Zweiter Satz.", Take(c, 2, "Zweiter Satz."));
    }

    [Fact]
    public void Dictation_long_after_the_last_one_gets_no_leading_space()
    {
        var c = Create();
        Take(c, 1, "Erster Satz.");
        _now += 120_000;

        Assert.Equal("Zweiter Satz.", Take(c, 1, "Zweiter Satz."));
    }

    [Theory]
    [InlineData("Neue Zeile.", "Hallo.\n")]
    [InlineData("new line", "Hallo.\n")]
    [InlineData("Neuer Absatz.", "Hallo.\n\n")]
    public void Line_break_commands(string command, string expected)
    {
        Assert.Equal(expected, Take(Create(), 1, "Hallo.", command));
    }

    [Fact]
    public void No_space_after_a_line_break()
    {
        Assert.Equal("Hallo.\nWelt.", Take(Create(), 1, "Hallo.", "Neue Zeile.", "Welt."));
    }

    [Theory]
    [InlineData("Komma.", "Hallo Welt,")]
    [InlineData("Fragezeichen", "Hallo Welt?")]
    [InlineData("Punkt.", "Hallo Welt.")]
    [InlineData("exclamation mark", "Hallo Welt!")]
    public void Punctuation_commands_replace_the_held_full_stop(string command, string expected)
    {
        Assert.Equal(expected, Take(Create(), 1, "Hallo Welt.", command));
    }

    [Theory]
    [InlineData("Und dann weiter.", "Hallo, und dann weiter.")]
    [InlineData("And that is it.", "Hallo, and that is it.")]
    [InlineData("Berlin ist schön.", "Hallo, Berlin ist schön.")] // nouns and names keep their capital
    public void After_a_spoken_comma_small_words_continue_in_lower_case(string next, string expected)
    {
        Assert.Equal(expected, Take(Create(), 1, "Hallo.", "Komma.", next));
    }

    [Fact]
    public void Punctuation_command_is_followed_by_a_space_before_more_text()
    {
        Assert.Equal("Hallo, Welt.", Take(Create(), 1, "Hallo.", "Komma.", "Welt."));
    }

    [Fact]
    public void Delete_that_removes_the_last_piece()
    {
        Assert.Equal("Eins.", Take(Create(), 1, "Eins.", "Falsch.", "Lösch das."));
    }

    [Fact]
    public void After_delete_that_the_next_piece_knows_what_came_before()
    {
        Assert.Equal("Hallo.\nWeiter.", Take(Create(), 1, "Hallo.", "Neue Zeile.", "Falsch.", "Lösch das.", "Weiter."));
    }

    [Fact]
    public void Delete_that_twice_removes_two_pieces()
    {
        Assert.Equal("Eins.", Take(Create(), 1, "Eins.", "Zwei.", "Drei.", "Lösch das.", "Delete that."));
    }

    [Fact]
    public void Delete_that_reaches_into_the_previous_dictation_in_the_same_window()
    {
        var c = Create();
        string field = Take(c, 1, "Behalten.");
        field += Take(c, 1, "Weg damit.");
        _now += 5_000;

        field = Apply(field, Run(c, 1, "Lösch das."));

        Assert.Equal("Behalten.", field);
    }

    [Fact]
    public void Delete_that_does_nothing_in_another_window()
    {
        var c = Create();
        Take(c, 1, "Text.");

        Assert.Empty(Run(c, 2, "Lösch das."));
    }

    [Fact]
    public void After_an_edit_by_hand_the_next_dictation_gets_no_leading_space()
    {
        var c = Create();
        Take(c, 1, "Erster Satz.");

        c.Forget();

        Assert.Equal("Zweiter Satz.", Take(c, 1, "Zweiter Satz."));
    }

    [Fact]
    public void After_an_edit_by_hand_delete_that_cannot_reach_older_text()
    {
        var c = Create();
        Take(c, 1, "Behalten.");

        c.Forget();

        Assert.Empty(Run(c, 1, "Lösch das."));
    }

    [Fact]
    public void An_edit_by_hand_drops_the_held_full_stop()
    {
        var c = Create();
        c.BeginTake(1);
        c.Piece("Ich gehe heute.", last: false);

        c.Forget();

        Assert.Null(c.HeldText);
        Assert.Equal("Weiter.", Apply("", c.Piece("Weiter.", last: true)));
    }

    [Fact]
    public void Commands_only_count_as_a_whole_piece()
    {
        Assert.Equal("Wir brauchen eine neue Zeile im Code.",
            Take(Create(), 1, "Wir brauchen eine neue Zeile im Code."));
    }

    [Fact]
    public void Vocabulary_replaces_whole_words_ignoring_case()
    {
        var c = Create();
        c.Replacements = [new Replacement("open ai", "OpenAI"), new Replacement("scribe", "Scribe")];

        Assert.Equal("OpenAI und Scribe, nicht Scribes.", Take(c, 1, "Open AI und scribe, nicht Scribes."));
    }

    [Fact]
    public void Vocabulary_rule_that_removes_a_word_leaves_clean_spacing()
    {
        var c = Create();
        c.Replacements = [new Replacement("ähm", "")];

        Assert.Equal("Ich gehe, glaube ich.", Take(c, 1, "Ich ähm gehe ähm, glaube ich."));
    }

    [Fact]
    public void Vocabulary_applies_to_continuations()
    {
        var c = Create();
        c.Replacements = [new Replacement("kubernetes", "Kubernetes")];
        c.BeginTake(1);
        string field = Apply("", c.Piece("Wir nutzen.", last: false));

        field = Apply(field, c.Continue(" kubernetes.", last: true));

        Assert.Equal("Wir nutzen kubernetes.".Replace("kubernetes", "Kubernetes"), field);
    }

    [Fact]
    public void Blank_piece_types_nothing()
    {
        var c = Create();
        c.BeginTake(1);

        Assert.Empty(c.Piece("", last: false));
    }

    [Fact]
    public void Is_command_recognises_spoken_commands()
    {
        Assert.True(SpokenCommands.IsCommand("Neue Zeile."));
        Assert.True(SpokenCommands.IsCommand("  delete that "));
        Assert.False(SpokenCommands.IsCommand("Neue Zeilen sind gut."));
    }

    private static List<TextEdit> Run(TextComposer c, long target, string piece)
    {
        c.BeginTake(target);
        return [.. c.Piece(piece, last: true)];
    }
}

public class TextMergeTests
{
    [Theory]
    [InlineData("Ich gehe heute", "Ich gehe heute, wenn es nicht regnet.", ", wenn es nicht regnet.")]
    [InlineData("Ich gehe heute", "ich gehe heute wenn es regnet.", " wenn es regnet.")]
    [InlineData("Fertig", "Fertig. Nächstes Thema.", ". Nächstes Thema.")]
    public void Remainder_is_what_comes_after_the_words_already_typed(string typed, string combined, string expected)
    {
        Assert.True(TextMerge.TryRemainder(typed, combined, out string rest));
        Assert.Equal(expected, rest);
    }

    [Theory]
    [InlineData("Ich gehe heute", "Ich ging heute, wenn es regnet.")] // model changed a word
    [InlineData("Ich gehe heute", "Ich gehe heute.")] // nothing new
    [InlineData("Ich gehe heute", "Ich gehe")]
    public void No_remainder_when_the_typed_words_do_not_match(string typed, string combined)
    {
        Assert.False(TextMerge.TryRemainder(typed, combined, out _));
    }
}
