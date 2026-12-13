// Scribe engine benchmark (issue #1).
//
//   dotnet run -c Release --project bench/Scribe.Bench -- --engine parakeet --threads 4 --data data/bench/tatoeba
//
// Every clip is <name>.wav (16 kHz mono 16-bit) + <name>.txt (reference). Clip names start with
// the language ("de-", "en-"), used by --lang and for per-language WER.
// Latency is measured from "audio complete" to "text available", i.e. what the user waits for
// after releasing the button. The model is loaded once and warmed up first, like in the app.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using SherpaOnnx;
using Scribe.Bench;

var opts = Options.Parse(args);
var clips = Clip.LoadAll(opts.DataDirs).Where(c => opts.Lang is null || c.Lang == opts.Lang).ToList();
if (clips.Count == 0)
{
    Console.Error.WriteLine("No clips found.");
    return 1;
}

var proc = Process.GetCurrentProcess();
proc.Refresh();
long baseMem = proc.WorkingSet64;

var sw = Stopwatch.StartNew();
using var recognizer = new OfflineRecognizer(Engines.Config(opts));
long loadMs = sw.ElapsedMilliseconds;
proc.Refresh();
long loadedMem = proc.WorkingSet64;

string Transcribe(Clip clip)
{
    using var stream = recognizer.CreateStream();
    stream.AcceptWaveform(16000, clip.Samples);
    recognizer.Decode(stream);
    return stream.Result.Text.Trim();
}

// Warm-up: first inference allocates buffers and is not representative.
sw.Restart();
Transcribe(clips[0]);
long warmupMs = sw.ElapsedMilliseconds;

var label = opts.Label;
Console.WriteLine($"# {label}: load {loadMs} ms, warm-up {warmupMs} ms, RAM +{(loadedMem - baseMem) / 1_048_576} MB after load");

var rows = new List<Result>();
foreach (var clip in clips)
{
    var times = new List<double>();
    string hyp = "";
    for (int i = 0; i < opts.Repeats; i++)
    {
        sw.Restart();
        hyp = Transcribe(clip);
        times.Add(sw.Elapsed.TotalMilliseconds);
    }
    times.Sort();
    double median = times[times.Count / 2];
    var (edits, refWords) = Wer.Count(clip.Reference, hyp);
    var r = new Result(clip.Name, clip.Lang, clip.Seconds, median, edits, refWords, hyp, clip.Reference);
    rows.Add(r);
    Console.WriteLine($"{clip.Name,-12} {clip.Seconds,5:F1}s  {median,7:F0} ms  RTF {median / 1000 / clip.Seconds:F3}  WER {(double)edits / refWords,6:P1}  | {hyp}");
}

proc.Refresh();
long peakMem = proc.PeakWorkingSet64;

Console.WriteLine();
foreach (var group in rows.GroupBy(r => r.Lang).OrderBy(g => g.Key).Append(rows.GroupBy(_ => "all").Single()))
{
    var g = group.ToList();
    double wer = (double)g.Sum(r => r.Edits) / g.Sum(r => r.RefWords);
    double rtf = g.Sum(r => r.Ms) / 1000 / g.Sum(r => r.Seconds);
    var shortMs = g.Where(r => r.Seconds < 10).Select(r => r.Ms).OrderBy(x => x).ToList();
    var longMs = g.Where(r => r.Seconds >= 10).Select(r => r.Ms).OrderBy(x => x).ToList();
    string Med(List<double> l) => l.Count == 0 ? "-" : l[l.Count / 2].ToString("F0", CultureInfo.InvariantCulture);
    Console.WriteLine($"SUMMARY {label} lang={group.Key} clips={g.Count} WER={wer:P1} RTF={rtf:F3} median_ms_short(<10s)={Med(shortMs)} median_ms_long(>=10s)={Med(longMs)} max_ms={g.Max(r => r.Ms):F0}");
}
Console.WriteLine($"SUMMARY {label} load_ms={loadMs} ram_after_load_mb={(loadedMem - baseMem) / 1_048_576} peak_ws_mb={peakMem / 1_048_576}");

if (opts.CsvOut is { } csvPath)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
    var sb = new StringBuilder("engine,clip,lang,seconds,ms,edits,ref_words,hypothesis,reference\n");
    foreach (var r in rows)
        sb.AppendLine(string.Join(",", Csv(label), r.Name, r.Lang, r.Seconds.ToString("F2", CultureInfo.InvariantCulture),
            r.Ms.ToString("F0", CultureInfo.InvariantCulture), r.Edits, r.RefWords, Csv(r.Hyp), Csv(r.Ref)));
    File.WriteAllText(csvPath, sb.ToString(), Encoding.UTF8);
}
return 0;

static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

namespace Scribe.Bench
{
    internal sealed record Result(string Name, string Lang, double Seconds, double Ms, int Edits, int RefWords, string Hyp, string Ref);

    internal sealed class Options
    {
        public string Engine = "parakeet";
        public int Threads = 4;
        public string? Lang; // filter clips; for Whisper also fixes the language instead of auto-detect
        public int Repeats = 3;
        public string ModelsDir = "models";
        public List<string> DataDirs = new();
        public string? CsvOut;
        public string Label => $"{Engine}-t{Threads}{(Lang is null ? "" : "-" + Lang)}";

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--engine": o.Engine = args[++i]; break;
                    case "--threads": o.Threads = int.Parse(args[++i]); break;
                    case "--lang": o.Lang = args[++i]; break;
                    case "--repeats": o.Repeats = int.Parse(args[++i]); break;
                    case "--models": o.ModelsDir = args[++i]; break;
                    case "--data": o.DataDirs.Add(args[++i]); break;
                    case "--csv": o.CsvOut = args[++i]; break;
                    default: throw new ArgumentException($"Unknown argument {args[i]}");
                }
            }
            if (o.DataDirs.Count == 0) o.DataDirs.Add("data/bench/tatoeba");
            return o;
        }
    }

    internal static class Engines
    {
        public static OfflineRecognizerConfig Config(Options o)
        {
            var c = new OfflineRecognizerConfig();
            c.ModelConfig.NumThreads = o.Threads;
            c.ModelConfig.Provider = "cpu";
            c.ModelConfig.Debug = 0;
            c.DecodingMethod = "greedy_search";

            switch (o.Engine)
            {
                case "parakeet":
                {
                    var dir = Path.Combine(o.ModelsDir, "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8");
                    c.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
                    c.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
                    c.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
                    c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
                    c.ModelConfig.ModelType = "nemo_transducer";
                    break;
                }
                case "whisper":
                {
                    var dir = Path.Combine(o.ModelsDir, "sherpa-onnx-whisper-turbo");
                    c.ModelConfig.Whisper.Encoder = Path.Combine(dir, "turbo-encoder.int8.onnx");
                    c.ModelConfig.Whisper.Decoder = Path.Combine(dir, "turbo-decoder.int8.onnx");
                    c.ModelConfig.Whisper.Language = o.Lang ?? ""; // empty = auto-detect
                    c.ModelConfig.Whisper.Task = "transcribe";
                    c.ModelConfig.Whisper.TailPaddings = -1;
                    c.ModelConfig.Tokens = Path.Combine(dir, "turbo-tokens.txt");
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown engine {o.Engine}");
            }
            return c;
        }
    }

    internal sealed class Clip
    {
        public required string Name { get; init; }
        public required string Lang { get; init; }
        public required string Reference { get; init; }
        public required float[] Samples { get; init; }
        public double Seconds => Samples.Length / 16000.0;

        public static List<Clip> LoadAll(IEnumerable<string> dirs) =>
            dirs.SelectMany(d => Directory.GetFiles(d, "*.wav"))
                .OrderBy(p => p, StringComparer.Ordinal)
                .Where(p => File.Exists(Path.ChangeExtension(p, ".txt")))
                .Select(p => new Clip
                {
                    Name = Path.GetFileNameWithoutExtension(p),
                    Lang = Path.GetFileNameWithoutExtension(p).Split('-')[0],
                    Reference = File.ReadAllText(Path.ChangeExtension(p, ".txt"), Encoding.UTF8).Trim(),
                    Samples = Wav.Read16kMono(p),
                })
                .ToList();
    }

    internal static class Wav
    {
        public static float[] Read16kMono(string path)
        {
            using var br = new BinaryReader(File.OpenRead(path));
            if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException($"{path}: not RIFF");
            br.ReadInt32();
            if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException($"{path}: not WAVE");
            short channels = 0, bits = 0;
            int rate = 0;
            while (br.BaseStream.Position < br.BaseStream.Length)
            {
                string id = new(br.ReadChars(4));
                int size = br.ReadInt32();
                if (id == "fmt ")
                {
                    short format = br.ReadInt16();
                    channels = br.ReadInt16();
                    rate = br.ReadInt32();
                    br.ReadInt32();
                    br.ReadInt16();
                    bits = br.ReadInt16();
                    br.BaseStream.Seek(size - 16, SeekOrigin.Current);
                    if (format != 1) throw new InvalidDataException($"{path}: not PCM");
                }
                else if (id == "data")
                {
                    if (channels != 1 || rate != 16000 || bits != 16)
                        throw new InvalidDataException($"{path}: need 16 kHz mono 16-bit, got {rate} Hz {channels} ch {bits} bit");
                    var samples = new float[size / 2];
                    for (int i = 0; i < samples.Length; i++) samples[i] = br.ReadInt16() / 32768f;
                    return samples;
                }
                else
                {
                    br.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
                }
            }
            throw new InvalidDataException($"{path}: no data chunk");
        }
    }

    internal static class Wer
    {
        public static string[] Normalize(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s.ToLowerInvariant())
                sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
            return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Word-level Levenshtein distance after normalisation (case and punctuation ignored).</summary>
        public static (int Edits, int RefWords) Count(string reference, string hypothesis)
        {
            var r = Normalize(reference);
            var h = Normalize(hypothesis);
            var d = new int[r.Length + 1, h.Length + 1];
            for (int i = 0; i <= r.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= h.Length; j++) d[0, j] = j;
            for (int i = 1; i <= r.Length; i++)
            for (int j = 1; j <= h.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
            return (d[r.Length, h.Length], Math.Max(r.Length, 1));
        }
    }
}
