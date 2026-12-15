namespace Scribe.Core.Pipeline;

/// <summary>
/// Keeps the audio of one recording and cuts it into phrases where a voice detector heard the
/// speaker stop. Every sample ends up in exactly one phrase or in the rest, so nothing said is
/// lost between phrases. Sample positions count from the start of the recording.
/// Not thread-safe: the caller serialises access.
/// </summary>
public sealed class PhraseCutter
{
    private readonly int _padSamples;
    private readonly List<float> _buffer = [];
    private long _cutAt;

    /// <param name="padSamples">Audio kept after the end of speech, so the last syllable is not clipped.</param>
    public PhraseCutter(int padSamples)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(padSamples);
        _padSamples = padSamples;
    }

    /// <summary>A pause cuts only once this much audio has gathered since the last cut. 0: at every pause.</summary>
    public int MinSamples { get; set; }

    /// <summary>Samples appended since the start of the recording.</summary>
    public long Length => _cutAt + _buffer.Count;

    public void Append(ReadOnlySpan<float> samples) => _buffer.AddRange(samples);

    /// <summary>
    /// The detector heard speech end at <paramref name="endSample"/>. Returns the audio from the last
    /// cut up to that point plus padding, or null when that part was already handed out
    /// or is shorter than <see cref="MinSamples"/> (it then stays for the next cut).
    /// </summary>
    public float[]? SpeechEnded(long endSample)
    {
        long cut = Math.Min(endSample + _padSamples, Length);
        int count = (int)(cut - _cutAt);
        if (count <= 0 || count < MinSamples) return null;

        var phrase = _buffer.GetRange(0, count).ToArray();
        _buffer.RemoveRange(0, count);
        _cutAt = cut;
        return phrase;
    }

    /// <summary>A copy of everything after the last cut, leaving it in place.</summary>
    public float[] Peek() => _buffer.ToArray();

    /// <summary>Everything after the last cut. The cutter is empty afterwards.</summary>
    public float[] TakeRest()
    {
        var rest = _buffer.ToArray();
        _cutAt += _buffer.Count;
        _buffer.Clear();
        return rest;
    }

    /// <summary>Forgets everything for a new recording.</summary>
    public void Reset()
    {
        _buffer.Clear();
        _cutAt = 0;
    }
}
