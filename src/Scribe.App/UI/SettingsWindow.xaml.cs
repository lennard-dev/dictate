using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Scribe.App.Audio;
using Scribe.App.Input;
using Scribe.Core.Settings;
using Brushes = System.Windows.Media.Brushes;

namespace Scribe.App.UI;

/// <summary>
/// Settings: dictation, delete-word and send buttons, typing while speaking, online transcription,
/// clean-up and rewriting with Claude, vocabulary, microphone, autostart, indicator. Every change
/// applies at once (no Save button) through <see cref="Changed"/>.
/// To pick a new button, <see cref="CaptureStarted"/> asks the global hooks to catch the next
/// mouse button or key pressed anywhere (the old trigger is off meanwhile); the result comes
/// back through <see cref="OnCaptured"/>. <see cref="CaptureEnded"/> cancels.
/// </summary>
internal partial class SettingsWindow : Window
{
    private sealed record MicItem(string? Id, string Name);

    private ScribeSettings _settings;
    private bool _loading = true;
    private bool _capturing;
    private Slot _captureSlot;
    private bool _hasClaudeKey;
    private bool _hasDeepgramKey;

    public SettingsWindow(ScribeSettings settings, string version, bool hasClaudeKey, bool hasDeepgramKey)
    {
        _settings = settings;
        InitializeComponent();

        VersionText.Text = $"Version {version}";
        ShowButtons();
        LiveToggle.IsChecked = settings.TypeWhileSpeaking;
        OnlineToggle.IsChecked = settings.TranscribeOnline;
        CleanToggle.IsChecked = settings.CleanUp;
        AutostartToggle.IsChecked = Autostart.IsEnabled;
        IndicatorToggle.IsChecked = settings.ShowIndicator;
        ShowClaudeKey(hasClaudeKey, hasClaudeKey ? "A key is saved. Rewriting is on." : "No key. Rewriting and clean-up are off.");
        ShowDeepgramKey(hasDeepgramKey, hasDeepgramKey ? "A key is saved." : "No key. Dictation is transcribed on this computer.");
        SoundToggle.IsChecked = settings.SoundCues;
        FillerToggle.IsChecked = settings.RemoveFillers;
        VocabularyBox.Text = settings.Vocabulary.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        LoadMicrophones();

        Closing += (_, _) =>
        {
            if (_capturing) EndCapture(null);
            SaveVocabulary();
        };
        _loading = false;
    }

    public event Action<ScribeSettings>? Changed;
    public event Action? CaptureStarted;
    public event Action? CaptureEnded;
    public event Action? OpenLogRequested;
    public event Action<string>? ClaudeKeyEntered;
    public event Action? ClaudeKeyRemoved;
    public event Action<string>? DeepgramKeyEntered;
    public event Action? DeepgramKeyRemoved;

    /// <summary>Shows whether a Deepgram key is saved, with a status line. Busy disables the buttons.</summary>
    public void ShowDeepgramKey(bool saved, string status, bool busy = false)
    {
        DeepgramKeyStatus.Text = status;
        DeepgramSaveButton.IsEnabled = !busy;
        DeepgramRemoveButton.IsEnabled = saved && !busy;
        DeepgramKeyBox.IsEnabled = !busy;
        _hasDeepgramKey = saved;
        if (!busy) DeepgramKeyBox.Clear();
        ShowDependencies();
    }

    /// <summary>Switches online transcription on, as the toggle would.</summary>
    public void TurnOnOnline()
    {
        OnlineToggle.IsChecked = true;
        Apply(_settings with { TranscribeOnline = true });
        ShowDependencies();
    }

    /// <summary>The online toggles need a key; typing while speaking needs both of them off.</summary>
    private void ShowDependencies()
    {
        OnlineToggle.IsEnabled = _hasDeepgramKey;
        CleanToggle.IsEnabled = _hasClaudeKey;
        bool whole = (_hasDeepgramKey && _settings.TranscribeOnline) || (_hasClaudeKey && _settings.CleanUp);
        LiveToggle.IsEnabled = !whole;
        LiveHint.Visibility = whole ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DeepgramSave_Click(object sender, RoutedEventArgs e)
    {
        string key = DeepgramKeyBox.Password.Trim();
        if (key.Length == 0)
        {
            DeepgramKeyStatus.Text = "Paste your API key into the box first.";
            return;
        }
        DeepgramKeyEntered?.Invoke(key);
    }

    private void DeepgramRemove_Click(object sender, RoutedEventArgs e) => DeepgramKeyRemoved?.Invoke();

    private void OnlineToggle_Click(object sender, RoutedEventArgs e)
    {
        Apply(_settings with { TranscribeOnline = OnlineToggle.IsChecked == true });
        ShowDependencies();
    }

    private void CleanToggle_Click(object sender, RoutedEventArgs e)
    {
        Apply(_settings with { CleanUp = CleanToggle.IsChecked == true });
        ShowDependencies();
    }

    /// <summary>Shows whether a Claude key is saved, with a status line. Busy disables the buttons.</summary>
    public void ShowClaudeKey(bool saved, string status, bool busy = false)
    {
        ClaudeKeyStatus.Text = status;
        ClaudeSaveButton.IsEnabled = !busy;
        ClaudeRemoveButton.IsEnabled = saved && !busy;
        ClaudeKeyBox.IsEnabled = !busy;
        _hasClaudeKey = saved;
        if (!busy) ClaudeKeyBox.Clear();
        ShowDependencies();
    }

    private void ClaudeSave_Click(object sender, RoutedEventArgs e)
    {
        string key = ClaudeKeyBox.Password.Trim();
        if (key.Length == 0)
        {
            ClaudeKeyStatus.Text = "Paste your API key into the box first.";
            return;
        }
        ClaudeKeyEntered?.Invoke(key);
    }

    private void ClaudeRemove_Click(object sender, RoutedEventArgs e) => ClaudeKeyRemoved?.Invoke();

    public void ShowStatus(string text, System.Windows.Media.Color dot)
    {
        StatusText.Text = text;
        StatusDot.Fill = new SolidColorBrush(dot);
    }

    private void LoadMicrophones()
    {
        string defaultName = WasapiAudioCapture.DefaultMicrophoneName() is { } name
            ? $"Windows default ({name})"
            : "Windows default";
        var items = new List<MicItem> { new(null, defaultName) };
        items.AddRange(WasapiAudioCapture.ListMicrophones().Select(m => new MicItem(m.Id, m.Name)));

        // A chosen microphone that is unplugged right now stays selectable.
        if (_settings.MicrophoneId is { } id && items.All(i => i.Id != id))
            items.Add(new MicItem(id, "Chosen microphone (not connected)"));

        MicrophoneBox.ItemsSource = items;
        MicrophoneBox.SelectedItem = items.First(i => i.Id == _settings.MicrophoneId);
    }

    private void Apply(ScribeSettings settings)
    {
        _settings = settings;
        if (!_loading) Changed?.Invoke(settings);
    }

    private void VocabularyBox_LostFocus(object sender, RoutedEventArgs e) => SaveVocabulary();

    private void SaveVocabulary()
    {
        string text = VocabularyBox.Text.Replace("\r\n", "\n").TrimEnd();
        if (text != _settings.Vocabulary)
            Apply(_settings with { Vocabulary = text });
    }

    private void LiveToggle_Click(object sender, RoutedEventArgs e) =>
        Apply(_settings with { TypeWhileSpeaking = LiveToggle.IsChecked == true });

    private void MicrophoneBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MicrophoneBox.SelectedItem is MicItem item && item.Id != _settings.MicrophoneId)
            Apply(_settings with { MicrophoneId = item.Id });
    }

    private void AutostartToggle_Click(object sender, RoutedEventArgs e) =>
        Autostart.Set(AutostartToggle.IsChecked == true);

    private void IndicatorToggle_Click(object sender, RoutedEventArgs e) =>
        Apply(_settings with { ShowIndicator = IndicatorToggle.IsChecked == true });

    private void SoundToggle_Click(object sender, RoutedEventArgs e) =>
        Apply(_settings with { SoundCues = SoundToggle.IsChecked == true });

    private void FillerToggle_Click(object sender, RoutedEventArgs e) =>
        Apply(_settings with { RemoveFillers = FillerToggle.IsChecked == true });

    private void OpenLog_Click(object sender, RoutedEventArgs e) => OpenLogRequested?.Invoke();

    // ----- Picking the dictation, delete-word or send button -----

    private enum Slot { Dictation, Delete, Send }

    private void ChangeButton_Click(object sender, RoutedEventArgs e) => ToggleCapture(Slot.Dictation);

    private void DeleteChangeButton_Click(object sender, RoutedEventArgs e) => ToggleCapture(Slot.Delete);

    private void SendChangeButton_Click(object sender, RoutedEventArgs e) => ToggleCapture(Slot.Send);

    private void DeleteOffButton_Click(object sender, RoutedEventArgs e) => TurnOff(Slot.Delete);

    private void SendOffButton_Click(object sender, RoutedEventArgs e) => TurnOff(Slot.Send);

    private void TurnOff(Slot slot)
    {
        if (_capturing) EndCapture(null);
        if (Get(slot) is null) return;
        Apply(slot == Slot.Delete ? _settings with { DeleteWordButton = null } : _settings with { SendButton = null });
        ResetCaptureUi();
    }

    private TriggerBinding? Get(Slot slot) => slot switch
    {
        Slot.Dictation => _settings.Trigger,
        Slot.Delete => _settings.DeleteWordButton,
        _ => _settings.SendButton,
    };

    private (TextBlock Text, Border Cap, System.Windows.Controls.Button Change) Row(Slot slot) => slot switch
    {
        Slot.Dictation => (TriggerText, KeyCap, ChangeButton),
        Slot.Delete => (DeleteText, DeleteKeyCap, DeleteChangeButton),
        _ => (SendText, SendKeyCap, SendChangeButton),
    };

    private void ToggleCapture(Slot slot)
    {
        bool same = _capturing && _captureSlot == slot;
        if (_capturing) EndCapture(null);
        if (!same) BeginCapture(slot);
    }

    private void BeginCapture(Slot slot)
    {
        _capturing = true;
        _captureSlot = slot;
        var (text, cap, change) = Row(slot);
        text.Text = "Press…";
        cap.BorderBrush = Brush("AccentFillColorDefaultBrush", Brushes.DodgerBlue);
        change.Content = "Cancel";
        ShowHint("Press the button you want, anywhere: a mouse side button, the middle button, or a key you " +
                 "don't type with, like F13, Right Ctrl or Caps Lock. Esc cancels.", error: false);
        CaptureStarted?.Invoke();
    }

    /// <summary>The next button pressed (null: Escape). Called on the UI thread.</summary>
    public void OnCaptured(TriggerBinding? binding)
    {
        if (!_capturing) return;
        if (binding is null)
        {
            EndCapture(null);
            return;
        }
        string? problem = TriggerBinding.Validate(binding);
        if (problem is null && _captureSlot != Slot.Dictation && binding == _settings.Trigger)
            problem = "That is the dictation button.";
        if (problem is not null)
        {
            ShowHint($"{TriggerNames.Describe(binding)}: {problem} Press another one, or Esc to cancel.", error: true);
            CaptureStarted?.Invoke(); // keep listening
            return;
        }
        _capturing = false;
        // One button does one thing: whichever other slot had it before is turned off.
        TriggerBinding? Keep(TriggerBinding? current) => current == binding ? null : current;
        Apply(_captureSlot switch
        {
            Slot.Dictation => _settings with
            {
                Trigger = binding,
                DeleteWordButton = Keep(_settings.DeleteWordButton),
                SendButton = Keep(_settings.SendButton),
            },
            Slot.Delete => _settings with { DeleteWordButton = binding, SendButton = Keep(_settings.SendButton) },
            _ => _settings with { SendButton = binding, DeleteWordButton = Keep(_settings.DeleteWordButton) },
        });
        ResetCaptureUi();
    }

    /// <summary>Capture could not start (e.g. the hooks are not installed).</summary>
    public void OnCaptureUnavailable(string message)
    {
        _capturing = false;
        ResetCaptureUi();
        ShowHint(message, error: true);
    }

    private void EndCapture(TriggerBinding? _)
    {
        _capturing = false;
        ResetCaptureUi();
        CaptureEnded?.Invoke();
    }

    private void ResetCaptureUi()
    {
        foreach (var slot in Enum.GetValues<Slot>())
        {
            var (_, cap, change) = Row(slot);
            cap.ClearValue(Border.BorderBrushProperty);
            change.Content = "Change";
        }
        CaptureHint.Visibility = Visibility.Collapsed;
        ShowButtons();
    }

    private void ShowButtons()
    {
        foreach (var slot in Enum.GetValues<Slot>())
            Row(slot).Text.Text = Get(slot) is { } button ? TriggerNames.Describe(button) : "Off";
        DeleteOffButton.IsEnabled = _settings.DeleteWordButton is not null;
        SendOffButton.IsEnabled = _settings.SendButton is not null;
    }

    private void ShowHint(string text, bool error)
    {
        CaptureHint.Text = text;
        CaptureHint.Foreground = error
            ? Brush("SystemFillColorCriticalBrush", Brushes.IndianRed)
            : Brush("TextFillColorSecondaryBrush", Brushes.Gray);
        CaptureHint.Visibility = Visibility.Visible;
    }

    private System.Windows.Media.Brush Brush(string key, System.Windows.Media.Brush fallback) =>
        TryFindResource(key) as System.Windows.Media.Brush ?? fallback;
}
