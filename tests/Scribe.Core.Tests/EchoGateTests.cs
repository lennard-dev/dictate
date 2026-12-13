using Scribe.Core.Pipeline;

namespace Scribe.Core.Tests;

public class EchoGateTests
{
    // 10 ms blocks at 16 kHz with a constant level, so RMS equals the amplitude.
    private static float[] Block(double db) => Enumerable.Repeat((float)Math.Pow(10, db / 20), 160).ToArray();

    private static bool Muted(float[] block) => block.All(s => s == 0);

    [Fact]
    public void Quiet_mic_while_the_headphones_play_is_muted()
    {
        var gate = new EchoGate();
        var mic = Block(-62); // leak of game audio at -10 dBFS through the ear cups

        gate.Process(mic, playbackDb: -10);

        Assert.True(Muted(mic));
    }

    [Fact]
    public void Voice_well_above_the_leak_passes()
    {
        var gate = new EchoGate();
        var mic = Block(-30);

        gate.Process(mic, playbackDb: -10);

        Assert.False(Muted(mic));
    }

    [Fact]
    public void Nothing_is_muted_while_nothing_plays()
    {
        var gate = new EchoGate();
        var mic = Block(-70);

        gate.Process(mic, playbackDb: EchoGate.Silence);

        Assert.False(Muted(mic));
    }

    private static void Speak(EchoGate gate, int blocks = 3)
    {
        for (int i = 0; i < blocks; i++) gate.Process(Block(-30), playbackDb: -10);
    }

    [Fact]
    public void Quiet_end_of_a_word_right_after_speech_passes()
    {
        var gate = new EchoGate();
        Speak(gate);

        var tail = Block(-60);
        gate.Process(tail, playbackDb: -10);

        Assert.False(Muted(tail));
    }

    [Fact]
    public void Hangover_ends_after_about_150_ms()
    {
        var gate = new EchoGate();
        Speak(gate);
        for (int i = 0; i < 15; i++) gate.Process(Block(-62), playbackDb: -10);

        var later = Block(-62);
        gate.Process(later, playbackDb: -10);

        Assert.True(Muted(later));
    }

    [Fact]
    public void A_single_loud_block_of_leak_does_not_open_the_gate_for_what_follows()
    {
        // Leaked speech has the odd peak above the threshold; 10 ms alone is not the user talking.
        var gate = new EchoGate();
        gate.Process(Block(-30), playbackDb: -10);

        var next = Block(-62);
        gate.Process(next, playbackDb: -10);

        Assert.True(Muted(next));
    }

    [Fact]
    public void Learns_a_weaker_leak_and_then_lets_quieter_speech_through()
    {
        var gate = new EchoGate();
        var before = Block(-52);
        gate.Process(before, playbackDb: -10);
        Assert.True(Muted(before)); // the default assumes a leak 60 dB below the playback

        // Two seconds of a weaker leak: 75 dB below the playback.
        for (int i = 0; i < 200; i++) gate.Process(Block(-85), playbackDb: -10);

        var after = Block(-52);
        gate.Process(after, playbackDb: -10);
        Assert.False(Muted(after));
        Assert.InRange(gate.CouplingDb, -77, -73);
    }

    [Fact]
    public void Turns_itself_off_when_the_leak_is_as_loud_as_a_voice()
    {
        // Loudspeakers instead of headphones: muting would also swallow the user's voice.
        var gate = new EchoGate();
        for (int i = 0; i < 300; i++) gate.Process(Block(-25), playbackDb: -10);

        var mic = Block(-26);
        gate.Process(mic, playbackDb: -10);

        Assert.False(Muted(mic));
        Assert.False(gate.Active);
    }

    [Fact]
    public void Counts_muted_audio()
    {
        var gate = new EchoGate();
        gate.Process(Block(-62), playbackDb: -10);
        gate.Process(Block(-30), playbackDb: -10);

        Assert.Equal(160, gate.MutedSamples);
        Assert.Equal(320, gate.TotalSamples);

        gate.ResetCounts();
        Assert.Equal(0, gate.TotalSamples);
    }
}
