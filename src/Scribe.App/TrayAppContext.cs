using System.Diagnostics;
using System.Windows.Forms.Integration;
using Microsoft.Win32;
using Scribe.App.Audio;
using Scribe.App.Diagnostics;
using Scribe.App.Input;
using Scribe.App.Online;
using Scribe.App.Output;
using Scribe.App.Rewrite;
using Scribe.App.Speech;
using Scribe.App.Threading;
using Scribe.App.UI;
using Scribe.App.Updates;
using Scribe.Core.Pipeline;
using Scribe.Core.Settings;
using Scribe.Core.Trigger;
using WpfColor = System.Windows.Media.Color;

namespace Scribe.App;

/// <summary>
/// Tray application and composition root. Threads:
/// - UI (this one): tray icon, WPF windows and clipboard access.
/// - "Scribe hooks": mouse/keyboard hooks and the trigger state machine, nothing else.
/// - "Scribe control": opens and closes the microphone in response to trigger actions.
/// - "Scribe transcriber": runs the speech model and inserts the text, one utterance at a time.
/// </summary>
internal sealed class TrayAppContext : ApplicationContext
{
    private static readonly TimeSpan MaxRecording = TimeSpan.FromMinutes(5);

    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem;
    private readonly TrayIcons _icons = new();
    private readonly TaskCompletionSource<ISpeechEngine> _engine = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ClipboardTextInjector _injector;
    private readonly WasapiAudioCapture _audio;
    private readonly SerialWorker _control;
    private readonly SerialWorker _transcriber;
    private readonly DictationController _controller;
    private readonly bool _firstRun;

    private ScribeSettings _settings;
    private InputHookThread? _hooks;
    private SettingsWindow? _settingsWindow;
    private SetupWindow? _setupWindow;
    private RecordingIndicator? _indicator;
    private CancellationTokenSource? _download;
    private string? _loadingDetail;
    private DictationStatus? _shownStatus;
    private bool _shownRewriting;
    private bool _quitting;
    private readonly System.Threading.Timer _draftTimer;
    private readonly CuePlayer _cues = new();
    private bool _cueListening;
    private readonly Updater _updater;
    private string? _claudeKey;
    private DeepgramRecognizer? _deepgram;

    public TrayAppContext()
    {
        _ui = new WindowsFormsSynchronizationContext();
        Log.Info($"Scribe {Version} starting, pid {Environment.ProcessId}");

        _firstRun = !File.Exists(AppPaths.Settings);
        _settings = SettingsStore.Load(AppPaths.Settings);

        _statusItem = new ToolStripMenuItem { Enabled = false };
        var settingsItem = new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings());
        settingsItem.Font = new Font(settingsItem.Font, FontStyle.Bold);
        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add("Open log", null, (_, _) => OpenLog());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Dictate", null, (_, _) => Quit());

        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true, Icon = _icons[DictationStatus.Loading] };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowSettings(); };

        _injector = new ClipboardTextInjector(_ui);
        _audio = new WasapiAudioCapture(MaxRecording)
        {
            DeviceId = _settings.MicrophoneId,
        };
        _control = new SerialWorker("Scribe control");
        _transcriber = new SerialWorker("Scribe transcriber");
        _controller = new DictationController(_audio, _engine.Task, _injector, _transcriber,
            selection: new SelectionReader());
        UseClaudeKey(KeyStore.Claude.Load());
        UseDeepgramKey(KeyStore.Deepgram.Load());
        ApplyPipeline();
        _updater = new Updater(_ui,
            isIdle: () => _controller.Status == DictationStatus.Idle && _settingsWindow is null && _setupWindow is null,
            quit: Quit);

        _controller.StatusChanged += () => _ui.Post(_ =>
        {
            if (_controller.Status != DictationStatus.Idle) _updater.Activity();
            PlayCue();
            ShowStatus();
        }, null);
        _controller.Failed += message =>
        {
            Log.Warn(message);
            _ui.Post(_ => _tray.ShowBalloonTip(5000, "Dictate", message, ToolTipIcon.Warning), null);
        };
        ApplyVocabulary();
        _controller.RemoveFillers = _settings.RemoveFillers;
        _controller.Draft += text => _ui.Post(_ =>
        {
            if (_settings.ShowIndicator) _indicator?.ShowDraft(text);
        }, null);
        // Previews of what is being said, shown in the indicator. Only asked for while listening.
        _draftTimer = new System.Threading.Timer(_ =>
        {
            if (_settings.ShowIndicator && _controller.Status == DictationStatus.Listening)
                _control.Post(() => _controller.RequestDraft());
        }, null, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(400));
        _controller.Transcribed += u => Log.Info(
            $"Utterance: {u.AudioSeconds:0.0} s audio, transcribed in {u.TranscribeTime.TotalMilliseconds:0} ms, " +
            $"inserted in {u.InsertTime.TotalMilliseconds:0} ms, {u.Characters} chars ({u.How})");

        _audio.LimitReached += () => _hooks?.LimitReached();
        SystemEvents.SessionSwitch += OnSessionSwitch;

        StartHooks();
        ShowStatus();
        StartEngine();
        LoadVoiceDetector();
    }

    private static string Version =>
        Application.ProductVersion.Split('+')[0];

    // ----- Speech model -----

    private void LoadVoiceDetector() => Task.Run(() =>
    {
        try
        {
            _audio.Detector = VoiceDetector.TryLoad();
        }
        catch (Exception e)
        {
            Log.Error("Loading the voice detector failed; going on without it", e);
        }
    });

    private void StartEngine()
    {
        string? path = ModelLocator.TryFind(ParakeetEngine.ModelFolderName);
        if (path is not null)
        {
            LoadEngine(path);
            return;
        }

        Log.Info("Speech model not found, starting the one-time download");
        _setupWindow = new SetupWindow();
        ElementHost.EnableModelessKeyboardInterop(_setupWindow);
        _setupWindow.RetryRequested += () => _ = DownloadAsync();
        _setupWindow.QuitRequested += () =>
        {
            _setupWindow?.Finish();
            Quit();
        };
        _setupWindow.Show();
        _ = DownloadAsync();
    }

    private async Task DownloadAsync()
    {
        _download?.Cancel();
        _download = new CancellationTokenSource();
        var progress = new Progress<DownloadProgress>(p =>
        {
            _setupWindow?.ShowProgress(p);
            _loadingDetail = p.Stage switch
            {
                DownloadStage.Downloading when p.Total > 0 => $"Downloading the speech model ({100 * p.Done / p.Total}%)",
                DownloadStage.Downloading => "Downloading the speech model",
                DownloadStage.Unpacking => "Unpacking the speech model",
                _ => "Checking the speech model",
            };
            _shownStatus = null;
            ShowStatus();
        });

        try
        {
            string path = await ModelDownloader.DownloadAsync(AppPaths.Models, progress, _download.Token);
            _setupWindow?.ShowLoading();
            LoadEngine(path);
        }
        catch (OperationCanceledException)
        {
            // Quitting.
        }
        catch (Exception e)
        {
            Log.Error("Downloading the speech model failed", e);
            _setupWindow?.ShowError(
                $"{e.Message} Check the internet connection and try again. " +
                $"If GitHub is blocked here, copy the folder \"{ParakeetEngine.ModelFolderName}\" into {AppPaths.Models}.");
        }
    }

    private void LoadEngine(string path)
    {
        _loadingDetail = "Loading the speech model";
        _shownStatus = null;
        ShowStatus();

        Task.Run(() =>
        {
            try
            {
                _engine.TrySetResult(ParakeetEngine.Load(path));
                _ui.Post(_ => OnEngineReady(), null);
            }
            catch (Exception e)
            {
                Log.Error("Loading the speech model failed", e);
                _engine.TrySetException(e);
                _ui.Post(_ => _setupWindow?.ShowError($"The speech model could not be started: {e.Message}"), null);
            }
        });
    }

    private void OnEngineReady()
    {
        _loadingDetail = null;
        bool fromSetup = _setupWindow is not null;
        _setupWindow?.Finish();
        _setupWindow = null;

        if (_firstRun || fromSetup)
        {
            SettingsStore.Save(AppPaths.Settings, _settings);
            ShowSettings();
            _tray.ShowBalloonTip(5000, "Dictate is ready",
                $"Click into a text field, hold {TriggerNames.Describe(_settings.Trigger)} and speak.", ToolTipIcon.Info);
        }
    }

    // ----- Trigger -----

    private void StartHooks()
    {
        try
        {
            _hooks = new InputHookThread(_settings.Trigger, OnTrigger,
                [(_settings.DeleteWordButton, OnDeleteWord), (_settings.SendButton, OnSend)])
            {
                Busy = _controller.IsBusy,
            };
        }
        catch (Exception e)
        {
            _hooks = null;
            Log.Error("Installing the input hooks failed", e);
            _tray.ShowBalloonTip(5000, "Dictate", "Could not watch the dictation button. Dictation is off.", ToolTipIcon.Error);
        }
    }

    private void StopHooks()
    {
        var hooks = _hooks;
        _hooks = null;
        hooks?.Dispose();
        // A recording started with the old button would wait for a release that never comes.
        // Text already being transcribed is left alone.
        _control.Post(() =>
        {
            if (_controller.Status == DictationStatus.Listening)
                _controller.Handle(TriggerAction.Cancel);
        });
    }

    // Runs inside a hook callback: only queue the work.
    private void OnTrigger(TriggerAction action) => _control.Post(() => _controller.Handle(action));

    // Runs inside a hook callback: only queue the work. Through the control thread, so a release
    // pressed just before is handled first and its text is typed before the word is deleted.
    private void OnDeleteWord() => _control.Post(() => _controller.DeleteWord());

    // Runs inside a hook callback, like OnDeleteWord: Enter follows the text of a release just before.
    private void OnSend() => _control.Post(() => _controller.PressEnter());

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        // Locking the PC while recording: the button release happens on the lock screen, where
        // the hooks see nothing. Cancel instead of recording the room until the 5-minute limit.
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _hooks?.Cancel();
    }

    // ----- Settings -----

    private void ShowSettings()
    {
        if (_quitting) return;
        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == System.Windows.WindowState.Minimized)
                _settingsWindow.WindowState = System.Windows.WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }

        var window = new SettingsWindow(_settings, Version, hasClaudeKey: _claudeKey is not null, hasDeepgramKey: _deepgram is not null);
        ElementHost.EnableModelessKeyboardInterop(window);
        window.Changed += ApplySettings;
        window.CaptureStarted += () =>
        {
            if (_hooks is null)
            {
                window.OnCaptureUnavailable("Dictate cannot watch buttons right now (see log), so it cannot pick a new one.");
                return;
            }
            _hooks.BeginCapture(binding => _ui.Post(_ => _settingsWindow?.OnCaptured(binding), null));
        };
        window.CaptureEnded += () => _hooks?.EndCapture();
        window.OpenLogRequested += OpenLog;
        window.ClaudeKeyEntered += key => _ = SaveClaudeKeyAsync(window, key);
        window.ClaudeKeyRemoved += () =>
        {
            KeyStore.Claude.Delete();
            UseClaudeKey(null);
            ApplyPipeline();
            window.ShowClaudeKey(saved: false, "Key removed. Rewriting and clean-up are off.");
        };
        window.DeepgramKeyEntered += key => _ = SaveDeepgramKeyAsync(window, key);
        window.DeepgramKeyRemoved += () =>
        {
            KeyStore.Deepgram.Delete();
            UseDeepgramKey(null);
            ApplyPipeline();
            window.ShowDeepgramKey(saved: false, "Key removed. Dictation is transcribed on this computer.");
        };
        window.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = window;
        _shownStatus = null;
        ShowStatus();
        window.Show();
        window.Activate();
    }

    private void ApplySettings(ScribeSettings updated)
    {
        var previous = _settings;
        _settings = updated.Sanitized();
        try
        {
            SettingsStore.Save(AppPaths.Settings, _settings);
        }
        catch (Exception e)
        {
            Log.Warn($"Saving settings failed: {e.Message}");
        }

        _audio.DeviceId = _settings.MicrophoneId;
        ApplyPipeline();
        if (previous.Vocabulary != _settings.Vocabulary)
            ApplyVocabulary();
        _controller.RemoveFillers = _settings.RemoveFillers;
        if (!_settings.ShowIndicator) _indicator?.Conceal();
        if (_settings.SoundCues && !previous.SoundCues) _cues.PlayStart(); // let the user hear it

        if (previous.Trigger != _settings.Trigger || previous.DeleteWordButton != _settings.DeleteWordButton ||
            previous.SendButton != _settings.SendButton)
        {
            StopHooks();
            StartHooks();
        }
        if (previous.Trigger != _settings.Trigger)
            Log.Info($"Dictation button set to {TriggerNames.Describe(_settings.Trigger)}");
        if (previous.DeleteWordButton != _settings.DeleteWordButton)
            Log.Info(_settings.DeleteWordButton is { } delete
                ? $"Delete-word button set to {TriggerNames.Describe(delete)}"
                : "Delete-word button off");
        if (previous.SendButton != _settings.SendButton)
            Log.Info(_settings.SendButton is { } send
                ? $"Send button set to {TriggerNames.Describe(send)}"
                : "Send button off");

        _shownStatus = null;
        ShowStatus();
    }

    // ----- Online services (each needs the user's own key) -----

    /// <summary>Switches the parts of the pipeline on that are both wanted and possible. Used from the next press on.</summary>
    private void ApplyPipeline()
    {
        bool online = _settings.TranscribeOnline && _deepgram is not null;
        bool clean = _settings.CleanUp && _claudeKey is not null;
        bool typePhrases = _settings.TypeWhileSpeaking && !online && !clean;

        if (online != _controller.Online is not null) Log.Info($"Online transcription {(online ? "on" : "off")}");
        if (clean != _controller.Cleaner is not null) Log.Info($"Clean-up with Claude {(clean ? "on" : "off")}");

        _controller.Online = online ? _deepgram : null;
        _controller.Cleaner = clean ? new ClaudeCleaner(_claudeKey!) : null;
        _controller.TypePhrases = typePhrases;
        _audio.TypeWhileSpeaking = typePhrases;
    }

    private void ApplyVocabulary()
    {
        var rules = Vocabulary.Parse(_settings.Vocabulary);
        _controller.Replacements = rules;
        if (_deepgram is not null) _deepgram.Keyterms = Hints.From(rules);
    }

    private void UseDeepgramKey(string? key)
    {
        _deepgram = key is null ? null : new DeepgramRecognizer(key) { Keyterms = Hints.From(Vocabulary.Parse(_settings.Vocabulary)) };
    }

    /// <summary>Checks the key with Deepgram (half a second of silence), then stores it and switches online transcription on.</summary>
    private async Task SaveDeepgramKeyAsync(SettingsWindow window, string key)
    {
        key = key.Trim();
        window.ShowDeepgramKey(saved: _deepgram is not null, "Checking the key…", busy: true);
        string? problem;
        try
        {
            (bool refused, problem) = await new DeepgramRecognizer(key).VerifyAsync();
            if (refused) throw new InvalidOperationException(problem);
            KeyStore.Deepgram.Save(key);
        }
        catch (Exception e)
        {
            Log.Warn($"Deepgram key not saved: {e.Message}");
            window.ShowDeepgramKey(saved: _deepgram is not null, $"Not saved: {e.Message}");
            return;
        }
        UseDeepgramKey(key);
        window.ShowDeepgramKey(saved: true, problem is null
            ? "Key saved. Online transcription is on."
            : $"Key saved, but checking it failed: {problem}");
        window.TurnOnOnline(); // applies the settings, and with them the pipeline
    }

    private void UseClaudeKey(string? key)
    {
        bool wasOn = _controller.Rewriter is not null;
        _claudeKey = key;
        _controller.Rewriter = key is null ? null : new ClaudeRewriter(key);
        if (key is not null) SelectionReader.WarmUp();
        if (wasOn != (key is not null)) Log.Info(key is null ? "Rewrite with Claude off" : "Rewrite with Claude on");
    }

    /// <summary>Checks the key with Anthropic (no tokens spent), then stores it in Credential Manager.</summary>
    private async Task SaveClaudeKeyAsync(SettingsWindow window, string key)
    {
        key = key.Trim();
        window.ShowClaudeKey(saved: _controller.Rewriter is not null, "Checking the key…", busy: true);
        var (refused, problem) = await new ClaudeRewriter(key).VerifyAsync();
        if (refused)
        {
            Log.Warn($"Claude key not saved: {problem}");
            window.ShowClaudeKey(saved: _controller.Rewriter is not null, $"Not saved: {problem}");
            return;
        }
        try
        {
            KeyStore.Claude.Save(key);
        }
        catch (Exception e)
        {
            window.ShowClaudeKey(saved: _controller.Rewriter is not null, $"Not saved: {e.Message}");
            return;
        }
        UseClaudeKey(key);
        ApplyPipeline();
        window.ShowClaudeKey(saved: true, problem is null
            ? "Key saved. Select text, hold the dictation button and say what to change."
            : $"Key saved, but checking it failed: {problem}");
    }

    // ----- Status -----

    /// <summary>The start sound when recording begins, the stop sound when it ends (release or Escape).</summary>
    private void PlayCue()
    {
        bool listening = _controller.Status == DictationStatus.Listening;
        if (listening == _cueListening) return;
        _cueListening = listening;
        if (!_settings.SoundCues) return;
        if (listening) _cues.PlayStart();
        else _cues.PlayStop();
    }

    private void ShowStatus()
    {
        if (_quitting) return;
        var status = _controller.Status;
        bool rewriting = _controller.Rewriting;
        if (_hooks is not null) _hooks.Busy = _controller.IsBusy;
        if (status == _shownStatus && rewriting == _shownRewriting) return;
        _shownStatus = status;
        _shownRewriting = rewriting;

        string button = TriggerNames.Describe(_settings.Trigger);
        string text = status switch
        {
            DictationStatus.Loading => (_loadingDetail ?? "Loading the speech model") + "…",
            DictationStatus.Idle => $"Ready. Hold {button} to dictate",
            DictationStatus.Listening when rewriting => "Say how to rewrite the selection. Esc cancels",
            DictationStatus.Listening => "Listening. Esc cancels",
            DictationStatus.Transcribing when rewriting => "Rewriting with Claude…",
            DictationStatus.Transcribing => "Transcribing…",
            _ => "The speech model could not be loaded (see log)",
        };
        _tray.Icon = _icons[status];
        _tray.Text = Truncate($"Dictate: {text}", 127);
        _statusItem.Text = text;

        _settingsWindow?.ShowStatus(text, status switch
        {
            DictationStatus.Idle => WpfColor.FromRgb(0x22, 0xC5, 0x5E),
            DictationStatus.Listening => WpfColor.FromRgb(0xE5, 0x48, 0x4D),
            DictationStatus.Transcribing => WpfColor.FromRgb(0xF5, 0x9E, 0x0B),
            DictationStatus.Error => WpfColor.FromRgb(0xB9, 0x1C, 0x1C),
            _ => WpfColor.FromRgb(0x8B, 0x8D, 0x98),
        });

        UpdateIndicator(status, rewriting);
    }

    private void UpdateIndicator(DictationStatus status, bool rewriting)
    {
        if (!_settings.ShowIndicator)
        {
            _indicator?.Conceal();
            return;
        }
        switch (status)
        {
            case DictationStatus.Listening:
                _indicator ??= new RecordingIndicator(() => _audio.Level);
                _indicator.ShowListening(rewriting);
                break;
            case DictationStatus.Transcribing:
                _indicator ??= new RecordingIndicator(() => _audio.Level);
                _indicator.ShowTranscribing(rewriting);
                break;
            default:
                _indicator?.Conceal();
                break;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static void OpenLog()
    {
        if (File.Exists(Log.FilePath))
            Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true });
    }

    // ----- Exit -----

    /// <summary>
    /// Stops listening at once, lets a dictation in flight finish (so it is pasted and the
    /// clipboard restored) while the UI thread keeps pumping, then exits.
    /// </summary>
    private void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        Log.Info("Scribe exiting");

        _download?.Cancel();
        StopHooks();
        _tray.Visible = false;
        _settingsWindow?.Close();
        _indicator?.Conceal();

        Task.Run(() =>
        {
            _control.Drain(TimeSpan.FromSeconds(2));
            if (!_transcriber.Drain(TimeSpan.FromSeconds(15)))
                Log.Warn("A dictation was still running at exit");
        }).ContinueWith(_ => _ui.Post(_ => ExitThread(), null), TaskScheduler.Default);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _draftTimer.Dispose();
            _hooks?.Dispose();
            _control.Dispose();
            _transcriber.Dispose();
            _audio.Dispose();
            _audio.Detector?.Dispose();
            if (_engine.Task.IsCompletedSuccessfully)
                _engine.Task.Result.Dispose();
            _indicator?.Close();
            _tray.Visible = false;
            _tray.Dispose();
            _injector.Dispose();
            _icons.Dispose();
            _cues.Dispose();
            _updater.Dispose();
        }
        base.Dispose(disposing);
    }
}
