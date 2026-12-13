using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Scribe.Core.Pipeline;

namespace Scribe.App.UI;

/// <summary>
/// Tray icons: the app's rounded square with the waveform, in a colour per status
/// (indigo ready, red listening, amber transcribing, grey loading, dark red with a bar on error).
/// Same shapes as scripts/make-icon.ps1.
/// </summary>
internal sealed class TrayIcons : IDisposable
{
    private readonly Dictionary<DictationStatus, Icon> _icons = new();

    public TrayIcons()
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        _icons[DictationStatus.Loading] = Make(size, Color.FromArgb(139, 141, 152), dim: true);
        _icons[DictationStatus.Idle] = Make(size, Color.FromArgb(99, 102, 241));
        _icons[DictationStatus.Listening] = Make(size, Color.FromArgb(229, 72, 77));
        _icons[DictationStatus.Transcribing] = Make(size, Color.FromArgb(245, 158, 11));
        _icons[DictationStatus.Error] = Make(size, Color.FromArgb(150, 30, 30), error: true);
    }

    public Icon this[DictationStatus status] => _icons[status];

    private static Icon Make(int size, Color color, bool dim = false, bool error = false)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float inset = size * 0.04f;
            float side = size - 2 * inset;
            using (var bg = RoundedRect(inset, inset, side, side, size * 0.22f))
            using (var brush = new SolidBrush(dim ? Color.FromArgb(200, color) : color))
                g.FillPath(brush, bg);

            using var white = new SolidBrush(Color.White);
            if (error)
            {
                // An exclamation mark instead of the waveform.
                float w = size * 0.14f;
                using var bar = RoundedRect(size / 2f - w / 2, size * 0.2f, w, size * 0.4f, w / 2);
                g.FillPath(white, bar);
                g.FillEllipse(white, size / 2f - w / 2, size * 0.68f, w, w);
            }
            else
            {
                float[] heights = size <= 20 ? [0.40f, 0.78f, 0.40f] : [0.30f, 0.62f, 0.92f, 0.62f, 0.30f];
                int n = heights.Length;
                float area = side * 0.56f;
                float barW = area / (n * 2 - 1);
                float x0 = size / 2f - area / 2;
                for (int i = 0; i < n; i++)
                {
                    float h = Math.Max(barW, side * 0.56f * heights[i]);
                    using var bar = RoundedRect(x0 + i * 2 * barW, size / 2f - h / 2, barW, h, barW / 2);
                    g.FillPath(white, bar);
                }
            }
        }

        IntPtr handle = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = Math.Min(2 * r, Math.Min(w, h));
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values) icon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
