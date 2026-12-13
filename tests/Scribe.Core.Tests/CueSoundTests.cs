using Scribe.Core.Audio;

namespace Scribe.Core.Tests;

public class CueSoundTests
{
    private const int Rate = 48000;

    public static TheoryData<string> Cues => new() { "start", "stop" };

    private static float[] Make(string cue) => cue == "start" ? CueSound.Start(Rate) : CueSound.Stop(Rate);

    [Theory]
    [MemberData(nameof(Cues))]
    public void A_cue_is_short_and_quiet_but_audible(string cue)
    {
        float[] samples = Make(cue);
        float peak = samples.Max(Math.Abs);

        Assert.InRange(samples.Length, Rate * 60 / 1000, Rate * 150 / 1000);
        Assert.InRange(peak, 0.02f, 0.08f);
    }

    [Theory]
    [MemberData(nameof(Cues))]
    public void A_cue_fades_in_and_out_so_it_does_not_click(string cue)
    {
        float[] samples = Make(cue);
        float peak = samples.Max(Math.Abs);

        Assert.True(Math.Abs(samples[0]) < 0.001f);
        Assert.True(Math.Abs(samples[^1]) < 0.001f);
        // The first and last millisecond stay well below the peak.
        int ms = Rate / 1000;
        Assert.True(samples.Take(ms).Max(Math.Abs) < peak * 0.5f);
        Assert.True(samples.TakeLast(ms).Max(Math.Abs) < peak * 0.1f);
    }

    [Fact]
    public void The_start_cue_rises_and_the_stop_cue_falls()
    {
        float[] start = CueSound.Start(Rate);
        float[] stop = CueSound.Stop(Rate);

        Assert.True(Pitch(FirstHalf(start)) < Pitch(SecondHalf(start)));
        Assert.True(Pitch(FirstHalf(stop)) > Pitch(SecondHalf(stop)));
    }

    [Fact]
    public void Wav_is_16_bit_mono_pcm_with_a_correct_header()
    {
        float[] samples = [0f, 0.5f, -0.5f, 1f, -1f];

        byte[] wav = CueSound.ToWav(samples, Rate);

        Assert.Equal(44 + samples.Length * 2, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(1, BitConverter.ToInt16(wav, 20));   // PCM
        Assert.Equal(1, BitConverter.ToInt16(wav, 22));   // mono
        Assert.Equal(Rate, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(samples.Length * 2, BitConverter.ToInt32(wav, 40));
        Assert.Equal(short.MaxValue, BitConverter.ToInt16(wav, 44 + 3 * 2));
        Assert.Equal(-short.MaxValue, BitConverter.ToInt16(wav, 44 + 4 * 2));
    }

    private static float[] FirstHalf(float[] s) => s[..(s.Length / 2)];

    private static float[] SecondHalf(float[] s) => s[(s.Length / 2)..];

    // Rising zero crossings per second: the frequency of whichever note dominates.
    private static double Pitch(float[] s)
    {
        int crossings = 0;
        for (int i = 1; i < s.Length; i++)
            if (s[i - 1] < 0 && s[i] >= 0) crossings++;
        return crossings / (s.Length / (double)Rate);
    }
}
