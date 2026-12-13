using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Windows.Threading;

namespace Scribe.App.UI;

/// <summary>
/// The pill near the bottom of the screen while Scribe listens or transcribes. It must never
/// take focus: the dictation is pasted into whatever window has focus. So the window is
/// WS_EX_NOACTIVATE (clicking it does not activate it), WS_EX_TRANSPARENT (clicks go through)
/// and is shown with SW_SHOWNOACTIVATE.
/// </summary>
internal partial class RecordingIndicator : Window
{
    private readonly Func<float> _level;
    private readonly DispatcherTimer _timer;
    private readonly Rectangle[] _bars;
    private readonly float[] _smoothed = new float[5];
    private IntPtr _hwnd;
    private bool _listening;
    private int _tick;

    public RecordingIndicator(Func<float> level)
    {
        _level = level;
        InitializeComponent();
        _bars = [Bar0, Bar1, Bar2, Bar3, Bar4];
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Animate();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW);
        };
    }

    /// <param name="rewriting">Text is selected: what is said is the instruction for rewriting it.</param>
    public void ShowListening(bool rewriting = false)
    {
        _listening = true;
        Dot.Fill = new SolidColorBrush(rewriting
            ? System.Windows.Media.Color.FromRgb(0x8B, 0x5C, 0xF6)
            : System.Windows.Media.Color.FromRgb(0xE5, 0x48, 0x4D));
        Label.Text = rewriting ? "Rewrite selection" : "Listening";
        Hint.Text = rewriting ? "Say what to change" : "Esc to cancel";
        SetDraft("");
        Reveal();
    }

    /// <summary>Shows a preview of what is being said; empty hides it. Never logged.</summary>
    public void ShowDraft(string text)
    {
        if (!_listening || _hwnd == IntPtr.Zero) return;
        SetDraft(text);
        PlaceAtBottomCenter();
    }

    private void SetDraft(string text)
    {
        const int MaxChars = 70;
        text = text.Trim();
        if (text.Length > MaxChars)
        {
            // The end is what is being said now; cut at a word start.
            string tail = text[^MaxChars..];
            int space = tail.IndexOf(' ');
            text = "…" + (space >= 0 && space < 20 ? tail[(space + 1)..] : tail);
        }
        DraftText.Text = text;
        bool shown = text.Length > 0;
        DraftText.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        Hint.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ShowTranscribing(bool rewriting = false)
    {
        _listening = false;
        Dot.Fill = new SolidColorBrush(rewriting
            ? System.Windows.Media.Color.FromRgb(0x8B, 0x5C, 0xF6)
            : System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
        Label.Text = rewriting ? "Rewriting with Claude" : "Transcribing";
        Hint.Text = "Esc to cancel";
        SetDraft("");
        Reveal();
    }

    public void Conceal()
    {
        _timer.Stop();
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
    }

    private void Reveal()
    {
        if (_hwnd == IntPtr.Zero)
        {
            // First time: create the window (ShowActivated=False keeps focus where it is).
            Show();
        }
        else
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }
        PlaceAtBottomCenter();
        _timer.Start();
    }

    private void PlaceAtBottomCenter()
    {
        // The screen with the mouse on it; WinForms gives device pixels.
        var area = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        UpdateLayout();
        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1;
        int width = (int)Math.Round(ActualWidth * scaleX);
        int height = (int)Math.Round(ActualHeight * scaleY);
        int x = area.Left + (area.Width - width) / 2;
        int y = area.Bottom - height - (int)(48 * scaleY);
        SetWindowPos(_hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private void Animate()
    {
        _tick++;
        if (_listening)
        {
            // Map the peak level (0..1, speech is mostly 0.05-0.5) to bar heights, with a
            // little per-bar variation so it reads as a voice, not a meter.
            float level = Math.Min(1f, MathF.Sqrt(Math.Max(0f, _level())) * 1.4f);
            for (int i = 0; i < _bars.Length; i++)
            {
                float shape = i == 2 ? 1f : i is 1 or 3 ? 0.75f : 0.5f;
                float wobble = 0.85f + 0.15f * MathF.Sin(_tick * 0.45f + i * 1.3f);
                float target = level * shape * wobble;
                _smoothed[i] += (target - _smoothed[i]) * 0.45f;
                _bars[i].Height = 4 + 14 * _smoothed[i];
            }
        }
        else
        {
            // Transcribing: a soft wave running across the bars.
            for (int i = 0; i < _bars.Length; i++)
                _bars[i].Height = 5 + 6 * (0.5 + 0.5 * Math.Sin(_tick * 0.25 - i * 0.9));
        }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
