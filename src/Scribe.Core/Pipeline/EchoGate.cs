namespace Scribe.Core.Pipeline;

/// <summary>
/// Mutes microphone audio that is only the sound of the user's own headphones leaking into the
/// mic (game voice chat, videos). For each short block it compares the mic level with the level
/// the computer was playing at that moment: a block no louder than the leak that playback would
/// cause is set to silence. Measured on a USB headset at full volume: leak 56 dB below the
/// playback (99% of blocks below -37 dB), the user's voice above -30 dB, so the threshold sits
/// 24 dB above the typical leak. The strength of the leak (coupling) is learned from blocks
/// recorded while something plays. When the leak is about as loud as a voice (loudspeakers),
/// muting would swallow speech too, so the gate switches itself off.
/// Not thread-safe: one recording thread at a time.
/// </summary>
public sealed class EchoGate
{
    /// <summary>Playback level to pass when nothing is playing.</summary>
    public const double Silence = -120;

    // A block must be this much louder than the typical leak to count as the user's voice.
    private const double MarginDb = 24;
    // Starting guess for headphones (the measured headset was at -62 on this scale).
    private const double InitialCouplingDb = -60;
    // Leak stronger than this: loudspeakers, gate off.
    private const double MaxCouplingDb = -40;
    // Only blocks with this much playback teach the coupling.
    private const double LearnAboveDb = -40;
    // Learn from the last 10 s of such blocks. The lower quarter is leak without speech on top,
    // as long as the user is silent for at least a quarter of the time.
    private const int History = 1000;
    private const double Percentile = 0.25;
    // Keep the starting guess until there is one second to learn from.
    private const int MinHistory = 100;
    // Keep the quiet ends of words: this much audio after the user spoke always passes.
    private const int HangoverSamples = 16_000 * 150 / 1000;
    // Speaking means this much audio in a row above the threshold; leaked speech has lone peaks.
    private const int VoiceSamples = 16_000 * 30 / 1000;

    private readonly double[] _history = new double[History];
    private int _historyCount;
    private int _historyNext;
    private int _hangover;
    private int _aboveRun;

    /// <summary>Learned leak strength in dB: mic level minus playback level when only the leak is heard.</summary>
    public double CouplingDb { get; private set; } = InitialCouplingDb;

    /// <summary>False when the leak is too strong to tell apart from a voice.</summary>
    public bool Active => CouplingDb < MaxCouplingDb;

    public long MutedSamples { get; private set; }

    public long TotalSamples { get; private set; }

    /// <summary>Mutes <paramref name="block"/> in place if it is only headphone leak.</summary>
    /// <param name="playbackDb">Loudest playback level (dBFS) around the time the block was recorded.</param>
    public void Process(Span<float> block, double playbackDb)
    {
        if (block.IsEmpty) return;
        TotalSamples += block.Length;
        double micDb = LevelDb(block);

        if (playbackDb > LearnAboveDb)
            Learn(micDb - playbackDb);

        if (!Active) return;

        if (micDb > playbackDb + CouplingDb + MarginDb)
        {
            _aboveRun += block.Length;
            if (_aboveRun >= VoiceSamples)
                _hangover = HangoverSamples; // the user's voice
            return;
        }
        _aboveRun = 0;

        if (_hangover > 0)
        {
            _hangover -= block.Length;
            return;
        }

        block.Clear();
        MutedSamples += block.Length;
    }

    /// <summary>Starts counting for a new recording. The learned coupling is kept.</summary>
    public void ResetCounts()
    {
        MutedSamples = 0;
        TotalSamples = 0;
        _hangover = 0;
        _aboveRun = 0;
    }

    private void Learn(double differenceDb)
    {
        _history[_historyNext] = differenceDb;
        _historyNext = (_historyNext + 1) % History;
        if (_historyCount < History) _historyCount++;
        if (_historyCount < MinHistory) return;

        var sorted = _history.AsSpan(0, _historyCount).ToArray();
        Array.Sort(sorted);
        CouplingDb = sorted[(int)(Percentile * (_historyCount - 1))];
    }

    private static double LevelDb(ReadOnlySpan<float> block)
    {
        double sum = 0;
        foreach (float s in block) sum += (double)s * s;
        return 10 * Math.Log10(sum / block.Length + 1e-12);
    }
}
