using System.Security.Cryptography;
using Scribe.App.Diagnostics;
using SherpaOnnx;

namespace Scribe.App.Speech;

/// <summary>
/// Silero VAD through sherpa-onnx: tells whether anyone spoke at all (the speech model invents a
/// "Yeah." for silence) and where the speaker paused. Used on the audio capture thread during a recording;
/// <see cref="Reset"/> between recordings, while no audio is flowing.
/// </summary>
internal sealed class VoiceDetector : IDisposable
{
    public const string FileName = "silero_vad.onnx";

    // github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx
    private const string Sha256 = "9E2449E1087496D8D4CABA907F23E0BD3F78D91FA552479BB9C23AC09CBB1FD6";

    private const int SampleRate = 16_000;
    private const int Window = 512;

    private readonly VoiceActivityDetector _vad;
    private readonly float[] _window = new float[Window];
    private int _filled;

    private VoiceDetector(VoiceActivityDetector vad)
    {
        _vad = vad;
    }

    /// <summary>
    /// Loads the detector shipped next to Scribe.exe (or, in development, from the models folder).
    /// Returns null when it is missing or does not match the pinned hash: dictation then works without it.
    /// </summary>
    public static VoiceDetector? TryLoad()
    {
        string? path = Find();
        if (path is null)
        {
            Log.Warn($"{FileName} not found; silence is not recognised and text is typed when the button is released");
            return null;
        }

        string actual;
        using (var stream = File.OpenRead(path))
            actual = Convert.ToHexString(SHA256.HashData(stream));
        if (actual != Sha256)
        {
            Log.Warn($"{path} does not match the expected checksum; silence is not recognised and text is typed when the button is released");
            return null;
        }

        var config = new VadModelConfig();
        config.SileroVad.Model = path;
        config.SileroVad.Threshold = 0.5f;
        // A pause this long ends a phrase. Shorter cuts mid-sentence; longer feels laggy.
        config.SileroVad.MinSilenceDuration = 0.5f;
        // 0.25 misses a quick "no" or "ja" (0.15 to 0.25 s); noise and clicks stay unheard at 0.15 too.
        config.SileroVad.MinSpeechDuration = 0.15f;
        // Someone who never pauses still gets text every 15 s.
        config.SileroVad.MaxSpeechDuration = 15f;
        config.SileroVad.WindowSize = Window;
        config.SampleRate = SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        config.Debug = 0;

        return new VoiceDetector(new VoiceActivityDetector(config, 60));
    }

    private static string? Find()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, FileName);
        if (File.Exists(beside)) return beside;

        return ModelLocator.TryFindFile(FileName);
    }

    /// <summary>
    /// Feeds 16 kHz audio. Adds to <paramref name="speechEnds"/> the sample position (from the
    /// start of the recording) where each finished stretch of speech ended.
    /// </summary>
    public void Accept(ReadOnlySpan<float> samples, List<long> speechEnds)
    {
        while (samples.Length > 0)
        {
            int n = Math.Min(Window - _filled, samples.Length);
            samples[..n].CopyTo(_window.AsSpan(_filled));
            _filled += n;
            samples = samples[n..];
            if (_filled < Window) break;

            _vad.AcceptWaveform(_window);
            _filled = 0;

            while (!_vad.IsEmpty())
            {
                var segment = _vad.Front();
                speechEnds.Add(segment.Start + segment.Samples.Length);
                _vad.Pop();
            }
        }
    }

    /// <summary>Whether someone is speaking at the end of what it heard so far.</summary>
    public bool Speaking => _vad.IsSpeechDetected();

    /// <summary>Starts over for a new recording. Sample positions count from zero again (checked with sherpa-onnx 2.0.4).</summary>
    public void Reset()
    {
        _vad.Reset();
        _filled = 0;
    }

    public void Dispose() => _vad.Dispose();
}
