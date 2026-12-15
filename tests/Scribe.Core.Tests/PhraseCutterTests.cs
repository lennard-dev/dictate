using Scribe.Core.Pipeline;

namespace Scribe.Core.Tests;

public class PhraseCutterTests
{
    private static float[] Samples(int count, float start = 0) =>
        Enumerable.Range(0, count).Select(i => start + i).ToArray();

    [Fact]
    public void Phrase_runs_from_the_start_to_the_end_of_speech_plus_padding()
    {
        var cutter = new PhraseCutter(padSamples: 10);
        cutter.Append(Samples(100));

        var phrase = cutter.SpeechEnded(endSample: 50);

        Assert.Equal(Samples(60), phrase);
    }

    [Fact]
    public void Next_phrase_starts_where_the_last_one_was_cut()
    {
        var cutter = new PhraseCutter(padSamples: 10);
        cutter.Append(Samples(100));
        cutter.SpeechEnded(50);
        cutter.Append(Samples(100, start: 100));

        var phrase = cutter.SpeechEnded(150);

        Assert.Equal(Samples(100, start: 60), phrase);
    }

    [Fact]
    public void Padding_is_limited_to_what_was_recorded()
    {
        var cutter = new PhraseCutter(padSamples: 50);
        cutter.Append(Samples(80));

        var phrase = cutter.SpeechEnded(70);

        Assert.Equal(Samples(80), phrase);
    }

    [Fact]
    public void Speech_end_before_the_last_cut_gives_no_phrase()
    {
        var cutter = new PhraseCutter(padSamples: 10);
        cutter.Append(Samples(100));
        cutter.SpeechEnded(50);

        Assert.Null(cutter.SpeechEnded(40));
    }

    [Fact]
    public void Rest_is_everything_after_the_last_cut()
    {
        var cutter = new PhraseCutter(padSamples: 10);
        cutter.Append(Samples(100));
        cutter.SpeechEnded(50);

        Assert.Equal(Samples(40, start: 60), cutter.TakeRest());
        Assert.Empty(cutter.TakeRest());
    }

    [Fact]
    public void Rest_without_any_cut_is_the_whole_recording()
    {
        var cutter = new PhraseCutter(padSamples: 10);
        cutter.Append(Samples(30));
        cutter.Append(Samples(30, start: 30));

        Assert.Equal(Samples(60), cutter.TakeRest());
    }

    [Fact]
    public void Reset_starts_counting_from_zero_again()
    {
        var cutter = new PhraseCutter(padSamples: 0);
        cutter.Append(Samples(100));
        cutter.SpeechEnded(50);

        cutter.Reset();
        cutter.Append(Samples(20, start: 500));

        Assert.Equal(Samples(10, start: 500), cutter.SpeechEnded(10));
        Assert.Equal(20, cutter.Length);
    }

    [Fact]
    public void Pauses_before_the_minimum_length_do_not_cut()
    {
        var cutter = new PhraseCutter(padSamples: 0) { MinSamples = 100 };
        cutter.Append(new float[60]);
        Assert.Null(cutter.SpeechEnded(50));

        cutter.Append(new float[60]);
        Assert.Equal(110, cutter.SpeechEnded(110)!.Length);
        Assert.Equal(10, cutter.TakeRest().Length);
    }
}
