using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using Scribe.App.Diagnostics;

namespace Scribe.App.Speech;

public enum DownloadStage
{
    Downloading,
    Unpacking,
    Checking,
}

public readonly record struct DownloadProgress(DownloadStage Stage, long Done, long Total);

/// <summary>
/// Downloads the Parakeet model from the sherpa-onnx GitHub release on first start, unpacks
/// it next to the target, checks every file against a pinned SHA-256 and only then moves it
/// into place. A tampered or truncated download is never used.
/// </summary>
internal static class ModelDownloader
{
    public const string Url =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + ParakeetEngine.ModelFolderName + ".tar.bz2";

    // SHA-256 of the files the engine loads, taken from the copy benchmarked in docs/benchmark.md.
    // If upstream ever republishes the archive, the download fails loudly instead of loading it.
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["encoder.int8.onnx"] = "1AFBE69C1FFDABEE94755F42E4DAF1D93549131A3DA11356BDA84FCEF0F2C479",
        ["decoder.int8.onnx"] = "0222A86147299D4DEE90EDF95B6D13827EDB42AD8B7C9CF0B2582F030937C0B5",
        ["joiner.int8.onnx"] = "CBD02F3696E9944970111FB439D9C3FD365A80374565F13F2B9C7007D253FC98",
        ["tokens.txt"] = "D58544679EA4BC6AC563D1F545EB7D474BD6CFA467F0A6E2C1DC1C7D37E3C35D",
    };

    /// <summary>Downloads into <paramref name="modelsRoot"/> and returns the model folder.</summary>
    public static async Task<string> DownloadAsync(string modelsRoot, IProgress<DownloadProgress> progress, CancellationToken cancel)
    {
        string target = Path.Combine(modelsRoot, ParakeetEngine.ModelFolderName);
        string work = Path.Combine(modelsRoot, ".download");
        string archive = Path.Combine(work, ParakeetEngine.ModelFolderName + ".tar.bz2");
        string staging = Path.Combine(work, "unpacked");

        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(staging);
        var clock = Stopwatch.StartNew();

        try
        {
            await FetchAsync(archive, progress, cancel);
            Log.Info($"Model downloaded in {clock.Elapsed.TotalSeconds:0} s");

            progress.Report(new DownloadProgress(DownloadStage.Unpacking, 0, 0));
            await UnpackAsync(archive, staging, cancel);
            File.Delete(archive);

            string unpacked = Path.Combine(staging, ParakeetEngine.ModelFolderName);
            progress.Report(new DownloadProgress(DownloadStage.Checking, 0, 0));
            await Task.Run(() => Verify(unpacked), cancel);

            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(unpacked, target);
            Log.Info($"Model ready in {clock.Elapsed.TotalSeconds:0} s: {target}");
            return target;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
            catch (IOException e)
            {
                Log.Warn($"Could not clean up {work}: {e.Message}");
            }
        }
    }

    private static async Task FetchAsync(string file, IProgress<DownloadProgress> progress, CancellationToken cancel)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Scribe-dictation");
        using var response = await http.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();

        // HttpClient never follows an https -> http redirect; check anyway.
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("The model download was redirected to an insecure address.");

        long total = response.Content.Headers.ContentLength ?? 0;
        await using var source = await response.Content.ReadAsStreamAsync(cancel);
        await using var sink = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);

        var buffer = new byte[1 << 16];
        long done = 0;
        long lastReport = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancel)) > 0)
        {
            await sink.WriteAsync(buffer.AsMemory(0, read), cancel);
            done += read;
            if (done - lastReport > 1 << 20 || done == total)
            {
                lastReport = done;
                progress.Report(new DownloadProgress(DownloadStage.Downloading, done, total));
            }
        }
    }

    private static async Task UnpackAsync(string archive, string into, CancellationToken cancel)
    {
        // Full path, so a tar.exe planted on PATH is never used. Windows' bsdtar refuses
        // absolute paths and ".." entries by default.
        string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
        var start = new ProcessStartInfo(tar)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-xjf");
        start.ArgumentList.Add(archive);
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(into);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start tar.exe");
        string errors = await process.StandardError.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Unpacking the model failed (tar exit {process.ExitCode}): {errors.Trim()}");
    }

    private static void Verify(string folder)
    {
        foreach (var (name, hash) in Expected)
        {
            string path = Path.Combine(folder, name);
            if (!File.Exists(path))
                throw new InvalidOperationException($"The downloaded model is missing {name}.");

            using var stream = File.OpenRead(path);
            string actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!actual.Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The downloaded model file {name} does not match the expected checksum.");
        }
    }
}
