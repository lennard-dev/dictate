using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Scribe.App.Diagnostics;
using Scribe.Core.Pipeline;

namespace Scribe.App.Audio;

/// <summary>
/// Measures how loud the computer is playing (WASAPI loopback of the default output) while a
/// recording runs, so <see cref="EchoGate"/> can mute headphone sound that leaks into the mic.
/// Keeps only levels with timestamps, never the audio: other people's voices are not stored.
/// Start and Stop from the control thread; <see cref="LoudestDb"/> from any thread.
/// </summary>
// WasapiLoopbackCapture is marked obsolete in NAudio 3, like WasapiCapture; pinned at 3.3.0.
#pragma warning disable CS0618
internal sealed class PlaybackMonitor : IDisposable
{
    private const int Slots = 256; // ~2.5 s of 10 ms blocks

    private readonly object _gate = new();
    private readonly long[] _ticks = new long[Slots];
    private readonly double[] _levels = new double[Slots];
    private int _next;
    private int _count;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _device;
    private WaveFormat? _format;

    public void Start()
    {
        Stop();
        lock (_gate)
        {
            _count = 0;
            _next = 0;
        }
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var capture = new WasapiLoopbackCapture(device);
            _format = capture.WaveFormat;
            capture.DataAvailable += OnData;
            capture.StartRecording();
            _device = device;
            _capture = capture;
        }
        catch (Exception e)
        {
            // Without it the gate sees silence and mutes nothing: dictation works as before.
            Log.Warn($"Could not watch the sound output, headphone sound is not filtered: {e.Message}");
            Stop();
        }
    }

    public void Stop()
    {
        var capture = _capture;
        _capture = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnData;
            try
            {
                capture.Dispose(); // stops and waits for the capture thread
            }
            catch (Exception e)
            {
                Log.Warn($"Stopping the sound output watch failed: {e.Message}");
            }
        }
        _device?.Dispose();
        _device = null;
        // The levels stay until the next Start: the last mic blocks are judged after Stop.
    }

    /// <summary>Loudest playback level (dBFS) measured between the two <see cref="Stopwatch"/> timestamps.</summary>
    public double LoudestDb(long fromTicks, long toTicks)
    {
        double loudest = EchoGate.Silence;
        lock (_gate)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_ticks[i] >= fromTicks && _ticks[i] <= toTicks && _levels[i] > loudest)
                    loudest = _levels[i];
            }
        }
        return loudest;
    }

    // NAudio's loopback thread. Nothing arrives while nothing plays.
    private void OnData(object? sender, WaveInEventArgs e)
    {
        var format = _format;
        if (format is null || e.BytesRecorded == 0) return;

        double sum = 0;
        int count = 0;
        if (Pcm.IsIeeeFloat(format) && format.BitsPerSample == 32)
        {
            foreach (float s in MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded)))
            {
                sum += (double)s * s;
                count++;
            }
        }
        else
        {
            var mono = new List<float>();
            Pcm.AppendMono(e.Buffer.AsSpan(0, e.BytesRecorded), format, mono);
            foreach (float s in mono)
            {
                sum += (double)s * s;
                count++;
            }
        }
        if (count == 0) return;

        double level = 10 * Math.Log10(sum / count + 1e-12);
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _ticks[_next] = now;
            _levels[_next] = level;
            _next = (_next + 1) % Slots;
            if (_count < Slots) _count++;
        }
    }

    public void Dispose() => Stop();
}
