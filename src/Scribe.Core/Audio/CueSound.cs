namespace Scribe.Core.Audio;

/// <summary>
/// The quiet sounds at the start and end of a recording: two soft, short notes a fourth apart,
/// rising when recording starts and falling when it stops. Synthesized, so no audio files ship.
/// </summary>
public static class CueSound
{
    private const double Low = 659.26;   // E5
    private const double High = 880.00;  // A5
    private const double NoteSeconds = 0.070;
    private const double SecondNoteAt = 0.045;
    private const float Peak = 0.045f;   // about -27 dBFS: noticeable in a quiet room, never loud

    public static float[] Start(int sampleRate) => TwoNotes(sampleRate, Low, High);

    public static float[] Stop(int sampleRate) => TwoNotes(sampleRate, High, Low);

    private static float[] TwoNotes(int sampleRate, double first, double second)
    {
        int noteLength = (int)(NoteSeconds * sampleRate);
        int offset = (int)(SecondNoteAt * sampleRate);
        var samples = new float[offset + noteLength];
        AddNote(samples, 0, noteLength, first, sampleRate);
        AddNote(samples, offset, noteLength, second, sampleRate);

        float max = samples.Max(Math.Abs);
        for (int i = 0; i < samples.Length; i++) samples[i] *= Peak / max;
        return samples;
    }

    // A soft mallet-like tone: sine with a little second harmonic, quick fade-in, exponential
    // decay and a short fade to exactly zero, so neither end clicks.
    private static void AddNote(float[] target, int start, int length, double frequency, int sampleRate)
    {
        int attack = (int)(0.004 * sampleRate);
        int release = (int)(0.008 * sampleRate);
        double decay = 0.020 * sampleRate;
        for (int i = 0; i < length; i++)
        {
            double t = i / (double)sampleRate;
            double envelope = Math.Exp(-i / decay);
            if (i < attack) envelope *= 0.5 * (1 - Math.Cos(Math.PI * i / attack));
            int fromEnd = length - 1 - i;
            if (fromEnd < release) envelope *= 0.5 * (1 - Math.Cos(Math.PI * fromEnd / release));
            double tone = Math.Sin(2 * Math.PI * frequency * t) + 0.12 * Math.Sin(4 * Math.PI * frequency * t);
            target[start + i] += (float)(envelope * tone);
        }
    }

    /// <summary>16-bit mono PCM WAV, for playing from memory.</summary>
    public static byte[] ToWav(ReadOnlySpan<float> samples, int sampleRate)
    {
        int dataBytes = samples.Length * 2;
        using var stream = new MemoryStream(44 + dataBytes);
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8);
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);                 // fmt chunk size
        w.Write((short)1);           // PCM
        w.Write((short)1);           // mono
        w.Write(sampleRate);
        w.Write(sampleRate * 2);     // bytes per second
        w.Write((short)2);           // block align
        w.Write((short)16);          // bits per sample
        w.Write("data"u8);
        w.Write(dataBytes);
        foreach (float s in samples)
            w.Write((short)Math.Round(Math.Clamp(s, -1f, 1f) * short.MaxValue));
        w.Flush();
        return stream.ToArray();
    }
}
