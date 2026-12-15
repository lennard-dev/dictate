using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Runtime.InteropServices;
using Scribe.App.Diagnostics;
using Scribe.App.Speech;
using Scribe.Core.Pipeline;

namespace Scribe.App.Audio;

/// <summary>
/// Records the chosen microphone (or the Windows default) through WASAPI (shared mode) and returns
/// 16 kHz mono float samples. The device is opened per recording, so the microphone
/// indicator only shows while dictating and a changed default device is picked up.
/// Audio is converted as it arrives and passed on through <see cref="Captured"/>. With a
/// <see cref="VoiceDetector"/>, each recording also says whether anyone spoke, and parts of it are
/// handed out through <see cref="Phrase"/> when the speaker pauses.
/// Call from one thread (the control thread). Opening the device takes tens of
/// milliseconds, which is why this never runs on the hook thread.
/// </summary>
// WasapiCapture is marked obsolete in NAudio 3 in favour of WasapiRecorder; it still works and
// is pinned at 3.3.0. Move to WasapiRecorderBuilder when touching this next.
#pragma warning disable CS0618
internal sealed class WasapiAudioCapture : IAudioCapture, IDisposable
{
    public const int TargetRate = 16_000;

    // Kept after the detected end of speech, so the last syllable is not clipped.
    private const int PhrasePadSamples = TargetRate / 5;

    // When the text is typed on release anyway, parts are only cut to get a head start on long
    // dictations: the model does better the more of the sentence it hears.
    private const int MinPartSamples = TargetRate * 20;

    // Windows keeps this much audio while the capture thread waits for the processor. It does not
    // delay anything: the thread is woken for every 10 ms block.
    private const int DeviceBufferMs = 300;

    private readonly TimeSpan _maxDuration;
    private readonly object _gate = new();
    private readonly List<float> _block = [];
    private readonly List<long> _speechEnds = [];
    private readonly PhraseCutter _audio = new(PhrasePadSamples);
    private readonly PlaybackMonitor _playback = new();
    private readonly EchoGate _echoGate = new();
    // Blocks wait this long before the echo gate decides on them: Windows reports what is playing
    // in bursts up to ~100 ms late, and without it the start of each leaked voice slips through.
    private static readonly long GateDelayTicks = Stopwatch.Frequency * 120 / 1000;
    private static readonly long GateLookBackTicks = Stopwatch.Frequency * 150 / 1000;
    private readonly Queue<(float[] Block, long EndTicks)> _pending = new();

    private MMDevice? _device;
    private WasapiCapture? _capture;
    private ManualResetEventSlim? _stopped;
    private WaveFormat? _format;
    private bool _isFloat;
    private Pcm.StreamResampler? _resampler;
    private VoiceDetector? _activeDetector;
    private long _maxSamples;
    private bool _limitHit;
    private Stopwatch? _sinceStart;
    private bool _firstDataSeen;
    private long _lastDataTicks;
    private long _longestGapTicks;
    private bool _heardVoice;
    private volatile string? _deviceId;
    private volatile float _level;
    private volatile VoiceDetector? _detector;
    private volatile bool _typeWhileSpeaking;

    public WasapiAudioCapture(TimeSpan maxDuration)
    {
        _maxDuration = maxDuration;
    }

    /// <summary>Raised once per recording, on the audio thread, when the maximum length is reached.</summary>
    public event Action? LimitReached;

    public event Action<Recording>? Phrase;

    public event Action<float[]>? Captured;

    /// <summary>Set once the voice detector has loaded. Until then, and without it, recordings come in one piece.</summary>
    public VoiceDetector? Detector
    {
        get => _detector;
        set => _detector = value;
    }

    /// <summary>Hand out a phrase at every pause, instead of only long parts. Takes effect on the next recording.</summary>
    public bool TypeWhileSpeaking
    {
        get => _typeWhileSpeaking;
        set => _typeWhileSpeaking = value;
    }

    /// <summary>Endpoint id of the microphone to use; null = Windows default. Takes effect on the next recording.</summary>
    public string? DeviceId
    {
        get => _deviceId;
        set => _deviceId = value;
    }

    /// <summary>Peak level of the latest audio block, 0..1, for the recording indicator. 0 when idle.</summary>
    public float Level => _level;

    /// <summary>Active recording devices: (endpoint id, name).</summary>
    public static List<(string Id, string Name)> ListMicrophones()
    {
        var result = new List<(string, string)>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                    result.Add((device.ID, device.FriendlyName));
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Listing microphones failed: {e.Message}");
        }
        return result;
    }

    /// <summary>Name of the current Windows default microphone, or null.</summary>
    public static string? DefaultMicrophoneName()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var device) && device is not null)
            {
                using (device) return device.FriendlyName;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Reading the default microphone failed: {e.Message}");
        }
        return null;
    }

    public void Start()
    {
        if (_capture is not null)
            Discard();

        _sinceStart = Stopwatch.StartNew();
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        string? wanted = _deviceId;
        if (wanted is not null)
        {
            try
            {
                device = enumerator.GetDevice(wanted);
                if (device.State != DeviceState.Active)
                {
                    device.Dispose();
                    device = null;
                }
            }
            catch (Exception)
            {
                device = null;
            }
            if (device is null)
                Log.Warn("The chosen microphone is not connected; using the Windows default");
        }
        if (device is null && (!enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out device) || device is null))
            throw new InvalidOperationException("No recording device found. Check Windows sound settings.");

        var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: DeviceBufferMs);
        var format = capture.WaveFormat;
        var detector = _detector;
        long preparedMs = _sinceStart.ElapsedMilliseconds;

        lock (_gate)
        {
            _audio.Reset();
            _audio.MinSamples = _typeWhileSpeaking ? 0 : MinPartSamples;
            _limitHit = false;
            _firstDataSeen = false;
            _longestGapTicks = 0;
            _heardVoice = false;
            _format = format;
            _isFloat = Pcm.IsIeeeFloat(format);
            _resampler = new Pcm.StreamResampler(format.SampleRate, TargetRate);
            _maxSamples = (long)(TargetRate * _maxDuration.TotalSeconds);
            // No audio flows yet, so the capture thread is not using the detector.
            detector?.Reset();
            _activeDetector = detector;
            _echoGate.ResetCounts();
            _pending.Clear();
        }

        var stopped = new ManualResetEventSlim(false);
        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null)
                Log.Error("Recording stopped with an error", e.Exception);
            stopped.Set();
        };

        try
        {
            capture.StartRecording();
        }
        catch
        {
            capture.Dispose();
            device.Dispose();
            stopped.Dispose();
            throw;
        }

        _device = device;
        _capture = capture;
        _stopped = stopped;
        long openMs = _sinceStart.ElapsedMilliseconds;
        // After the mic, so the first word is not delayed by it.
        _playback.Start();
        Log.Info($"Mic open in {openMs} ms (finding it {preparedMs} ms): \"{device.FriendlyName}\", {format.SampleRate} Hz, {format.Channels} ch, {format.BitsPerSample} bit{(_isFloat ? " float" : "")}" +
                 (detector is null ? ", no voice detector" : "") + (_typeWhileSpeaking ? ", typing while speaking" : ""));
    }

    public Recording Stop()
    {
        double wallSeconds = _sinceStart?.Elapsed.TotalSeconds ?? 0;
        if (!Close()) return new Recording([]);

        Recording rest;
        List<float[]> kept = [];
        long total;
        long gapMs;
        string echo;
        lock (_gate)
        {
            // Close() stopped the audio thread; decide on the last blocks with what is known now.
            // A phrase that ends in them stays part of the rest.
            _audio.MinSamples = int.MaxValue;
            List<Recording>? none = null;
            while (_pending.Count > 0)
                kept.Add(Admit(_pending.Dequeue(), ref none));

            echo = _echoGate.MutedSamples > 0 || !_echoGate.Active
                ? $"; muted {(double)_echoGate.MutedSamples / TargetRate:0.0} s of headphone sound, leak {_echoGate.CouplingDb:0} dB{(_echoGate.Active ? "" : ", filter off (leak too loud)")}"
                : "";
            total = _audio.Length;
            rest = new Recording(_audio.TakeRest(), _activeDetector is null ? null : _heardVoice);
            gapMs = _longestGapTicks * 1000 / Stopwatch.Frequency;
            _audio.Reset();
            _activeDetector = null;
        }

        foreach (var block in kept)
            Captured?.Invoke(block);

        // A device that wakes slowly delivers less audio than the time the button was held, and so
        // does one whose audio was lost because this process got no processor time (a long gap).
        Log.Info($"Recorded {(double)total / TargetRate:0.00} s of audio in a {wallSeconds:0.00} s window" +
                 (gapMs >= 100 ? $", longest gap {gapMs} ms" : "") + echo);

        return rest;
    }

    public Recording Peek()
    {
        lock (_gate) return _capture is null ? new([]) : new(_audio.Peek(), _activeDetector is null ? null : _heardVoice);
    }

    public void Discard()
    {
        Close();
        lock (_gate)
        {
            _audio.Reset();
            _activeDetector = null;
            _pending.Clear();
        }
    }

    private bool Close()
    {
        var capture = _capture;
        if (capture is null) return false;

        _playback.Stop();
        capture.StopRecording();
        if (!_stopped!.Wait(TimeSpan.FromSeconds(1)))
            Log.Warn("Recording did not stop within 1 s");

        capture.DataAvailable -= OnDataAvailable;
        capture.Dispose();
        _device?.Dispose();
        _stopped.Dispose();
        _capture = null;
        _device = null;
        _stopped = null;
        _level = 0;
        return true;
    }

    // Runs on NAudio's capture thread. Close() waits for this thread to finish, so no phrase
    // is raised after Stop or Discard returns.
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        bool raiseLimit = false;
        List<float[]>? kept = null;
        List<Recording>? phrases = null;
        lock (_gate)
        {
            if (_format is null || _resampler is null || e.BytesRecorded == 0) return;

            long now = Stopwatch.GetTimestamp();
            if (!_firstDataSeen)
            {
                _firstDataSeen = true;
                // The speech model can keep every core busy; audio must not wait behind it.
                Thread.CurrentThread.Priority = ThreadPriority.Highest;
                Log.Info($"First audio {_sinceStart?.ElapsedMilliseconds} ms after start");
            }
            else
            {
                _longestGapTicks = Math.Max(_longestGapTicks, now - _lastDataTicks);
            }
            _lastDataTicks = now;

            if (_limitHit) return;

            _block.Clear();
            Pcm.AppendMono(e.Buffer.AsSpan(0, e.BytesRecorded), _format, _block);
            var mono = CollectionsMarshal.AsSpan(_block);

            float peak = 0;
            foreach (float sample in mono)
                peak = Math.Max(peak, Math.Abs(sample));
            _level = Math.Min(1f, peak);

            var converted = _resampler.Process(mono);
            if (!converted.IsEmpty)
                _pending.Enqueue((converted.ToArray(), now));

            while (_pending.Count > 0 && _pending.Peek().EndTicks <= now - GateDelayTicks)
                (kept ??= []).Add(Admit(_pending.Dequeue(), ref phrases));

            if (_audio.Length >= _maxSamples)
            {
                _limitHit = true;
                raiseLimit = true;
            }
        }

        if (kept is not null)
        {
            foreach (var block in kept)
                Captured?.Invoke(block);
        }

        if (phrases is not null)
        {
            foreach (var phrase in phrases)
                Phrase?.Invoke(phrase);
        }

        if (raiseLimit)
        {
            Log.Info($"Recording reached the {_maxDuration.TotalMinutes:0} min limit");
            LimitReached?.Invoke();
        }
    }

    /// <summary>
    /// Mutes headphone leak in a block, then keeps it and lets the voice detector hear it.
    /// Returns the block as kept. Caller holds _gate. Phrases found are added to <paramref name="phrases"/>.
    /// </summary>
    private float[] Admit((float[] Block, long EndTicks) item, ref List<Recording>? phrases)
    {
        var (block, end) = item;
        long start = end - Stopwatch.Frequency * block.Length / TargetRate;
        _echoGate.Process(block, _playback.LoudestDb(start - GateLookBackTicks, end + GateDelayTicks));
        _audio.Append(block);

        if (_activeDetector is not { } detector) return block;
        try
        {
            _speechEnds.Clear();
            detector.Accept(block, _speechEnds);
            _heardVoice |= _speechEnds.Count > 0 || detector.Speaking;
            foreach (long speechEnd in _speechEnds)
            {
                if (_audio.SpeechEnded(speechEnd) is not { } phrase) continue;
                (phrases ??= []).Add(new Recording(phrase, _heardVoice));
                _heardVoice = detector.Speaking;
            }
        }
        catch (Exception ex)
        {
            // Keep recording; the rest comes in one piece on release.
            Log.Error("Voice detection failed; going on without it for this recording", ex);
            _activeDetector = null;
        }
        return block;
    }

    public void Dispose()
    {
        Discard();
        _playback.Dispose();
    }
}
