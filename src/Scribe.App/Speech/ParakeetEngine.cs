using System.Diagnostics;
using Scribe.App.Diagnostics;
using Scribe.Core.Pipeline;
using SherpaOnnx;

namespace Scribe.App.Speech;

/// <summary>
/// NVIDIA Parakeet TDT 0.6B v3 (int8) through sherpa-onnx, on the CPU.
/// 25 European languages with automatic language detection, punctuation and casing.
/// Load once at startup; <see cref="Transcribe"/> is called from one worker thread.
/// </summary>
internal sealed class ParakeetEngine : ISpeechEngine
{
    public const string ModelFolderName = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8";

    // Trailing silence so the decoder does not clip a last word that ends right at the
    // button release.
    private const int TailPaddingSamples = 16_000 * 3 / 10;

    private readonly OfflineRecognizer _recognizer;

    private ParakeetEngine(OfflineRecognizer recognizer)
    {
        _recognizer = recognizer;
    }

    public string Name => "Parakeet TDT 0.6B v3 int8";

    /// <param name="threads">4 was fastest on the test machine (Core Ultra 5 238V); more threads spill onto E-cores (docs/benchmark.md).</param>
    public static ParakeetEngine Load(string modelDir, int threads = 4)
    {
        var clock = Stopwatch.StartNew();

        string File(string name)
        {
            string path = Path.Combine(modelDir, name);
            if (!System.IO.File.Exists(path))
                throw new FileNotFoundException($"Model file missing: {path}", path);
            return path;
        }

        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Transducer.Encoder = File("encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = File("decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = File("joiner.int8.onnx");
        config.ModelConfig.Tokens = File("tokens.txt");
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";

        var engine = new ParakeetEngine(new OfflineRecognizer(config));
        long loadMs = clock.ElapsedMilliseconds;

        // The first decode allocates ONNX Runtime buffers; pay for it now, not on the first dictation.
        clock.Restart();
        engine.Transcribe(new float[16_000]);
        Log.Info($"{engine.Name} loaded in {loadMs} ms, warm-up {clock.ElapsedMilliseconds} ms, {threads} threads");
        return engine;
    }

    public string Transcribe(float[] samples16kMono)
    {
        var padded = new float[samples16kMono.Length + TailPaddingSamples];
        samples16kMono.CopyTo(padded, 0);

        using var stream = _recognizer.CreateStream();
        stream.AcceptWaveform(16_000, padded);
        _recognizer.Decode(stream);
        return stream.Result.Text;
    }

    public void Dispose() => _recognizer.Dispose();
}
