using Scribe.Core.Pipeline;

namespace Scribe.Core.Tests;

public class FillerWordsTests
{
    [Theory]
    [InlineData("and uh then we go", "and then we go")]
    [InlineData("We go, um, there.", "We go there.")]
    [InlineData("Ich gehe, äh, nach Hause.", "Ich gehe nach Hause.")]
    [InlineData("Das ist ähm wichtig", "Das ist wichtig")]
    [InlineData("hmm I don't know", "I don't know")]
    [InlineData("we need erm three", "we need three")]
    [InlineData("Ja, öhm, genau.", "Ja genau.")]
    public void Fillers_in_a_sentence_are_removed(string spoken, string typed) =>
        Assert.Equal(typed, FillerWords.Remove(spoken));

    [Theory]
    [InlineData("Uh, so we start.", "So we start.")]
    [InlineData("Ähm, ich weiß nicht.", "Ich weiß nicht.")]
    [InlineData("We go. Uh, then we stop.", "We go. Then we stop.")]
    public void A_sentence_that_started_with_a_filler_still_starts_with_a_capital(string spoken, string typed) =>
        Assert.Equal(typed, FillerWords.Remove(spoken));

    [Fact]
    public void A_lowercase_piece_stays_lowercase() =>
        Assert.Equal("so we start", FillerWords.Remove("uh, so we start"));

    [Theory]
    [InlineData("We go there, um.", "We go there.")]
    [InlineData("Is that right, uh?", "Is that right?")]
    [InlineData("We go. Um. Then we stop.", "We go. Then we stop.")]
    public void A_filler_before_the_end_of_a_sentence_leaves_one_full_stop(string spoken, string typed) =>
        Assert.Equal(typed, FillerWords.Remove(spoken));

    [Theory]
    [InlineData("Uh.")]
    [InlineData("Ähm")]
    [InlineData("um, uh")]
    public void A_piece_of_only_fillers_becomes_empty(string spoken) =>
        Assert.Equal("", FillerWords.Remove(spoken));

    [Theory]
    [InlineData("Wir treffen uns um 10 Uhr.")]
    [InlineData("Es geht um das Projekt.")]
    [InlineData("Um das zu schaffen, brauchen wir Zeit.")]
    [InlineData("Darum, warum und worum.")]
    [InlineData("I like it, like a lot.")]
    [InlineData("Ahmed and Uhland, the human hummed.")]
    [InlineData("uh-huh")]
    [InlineData("Das ist eh egal.")]
    public void Real_words_are_kept(string text) =>
        Assert.Equal(text, FillerWords.Remove(text));

    [Theory]
    [InlineData("Um, ich weiß nicht.", "Ich weiß nicht.")]
    [InlineData("so that's it, um.", "so that's it.")]
    public void Um_counts_as_a_filler_only_before_a_comma_or_the_end(string spoken, string typed) =>
        Assert.Equal(typed, FillerWords.Remove(spoken));

    [Fact]
    public void Text_without_fillers_is_unchanged()
    {
        const string text = "Hello, world. This is fine!  Two spaces stay.";
        Assert.Same(text, FillerWords.Remove(text));
    }
}
