using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace Scribe.App.Audio;

/// <summary>Converts WASAPI capture buffers to the 16 kHz mono float the speech model expects.</summary>
internal static class Pcm
{
    public static bool IsIeeeFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat ||
        (format is WaveFormatExtensible ext && ext.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);

    /// <summary>Downmixes interleaved frames to mono and appends them, at the source sample rate.</summary>
    public static void AppendMono(ReadOnlySpan<byte> bytes, WaveFormat format, List<float> target)
    {
        int channels = format.Channels;
        int bytesPerSample = format.BitsPerSample / 8;
        int frames = bytes.Length / format.BlockAlign;

        if (IsIeeeFloat(format) && bytesPerSample == 4)
        {
            var samples = MemoryMarshal.Cast<byte, float>(bytes);
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++) sum += samples[i * channels + c];
                target.Add(sum / channels);
            }
            return;
        }

        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
            {
                var s = bytes.Slice((i * channels + c) * bytesPerSample, bytesPerSample);
                sum += bytesPerSample switch
                {
                    2 => BitConverter.ToInt16(s) / 32768f,
                    3 => ((s[2] << 24) | (s[1] << 16) | (s[0] << 8)) / 2147483648f,
                    4 => BitConverter.ToInt32(s) / 2147483648f,
                    _ => 0f,
                };
            }
            target.Add(sum / channels);
        }
    }

    /// <summary>
    /// Band-limited resampling (WDL) of a stream that arrives in blocks, so audio can be used while
    /// it is still being recorded. One instance per recording; not thread-safe.
    /// </summary>
    public sealed class StreamResampler
    {
        private readonly WdlResampler? _resampler;
        private readonly double _ratio;
        private float[] _output = new float[4096];

        public StreamResampler(int rate, int targetRate)
        {
            if (rate == targetRate) return;
            _ratio = (double)targetRate / rate;
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false, 64, 32);
            _resampler.SetFilterParms(0.693f, 0.707f);
            _resampler.SetFeedMode(true); // driven by the input we have, not the output we want
            _resampler.SetRates(rate, targetRate);
        }

        /// <summary>Converts one block. The result is only valid until the next call and may be the input itself.</summary>
        public Span<float> Process(Span<float> input)
        {
            if (_resampler is null || input.Length == 0) return input;

            int needed = _resampler.ResamplePrepare(input.Length, 1, out Span<float> inBuffer);
            input[..Math.Min(needed, input.Length)].CopyTo(inBuffer);

            int maxOut = (int)(input.Length * _ratio) + 64;
            if (_output.Length < maxOut) _output = new float[maxOut * 2];
            int produced = _resampler.ResampleOut(_output, input.Length, maxOut, 1);
            return _output.AsSpan(0, produced);
        }
    }
}
