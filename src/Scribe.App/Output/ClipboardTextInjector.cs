using System.Runtime.InteropServices;
using System.Text;
using Scribe.App.Diagnostics;
using Scribe.Core.Pipeline;

namespace Scribe.App.Output;

/// <summary>
/// Inserts text by pasting: snapshot the clipboard, offer the text on it, send Ctrl+V, then put
/// the user's clipboard back. Falls back to typing Unicode key events when the clipboard is busy.
///
/// The text is offered with delayed rendering: the clipboard only promises CF_UNICODETEXT and
/// the data is handed over when the target app actually asks for it (WM_RENDERFORMAT). The old
/// clipboard is restored only after that, so a slow app or a remote desktop session that reads
/// the clipboard late gets the dictation, never the user's previous clipboard (which may be a
/// password). If nobody asks within <see cref="RenderTimeout"/>, the dictation stays on the
/// clipboard and the old content is not restored.
///
/// Clipboard calls run on the UI thread through the given context, because the clipboard
/// owner window must belong to a thread that pumps messages. Create this object on that thread.
/// Raw Win32 calls rather than WinForms' Clipboard class, so every format is copied byte for
/// byte without .NET trying to convert or deserialize it.
/// </summary>
internal sealed class ClipboardTextInjector : ITextInjector, IDisposable
{
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(5);

    /// <summary>After the target has read the text, a moment before the old clipboard comes back.</summary>
    private static readonly TimeSpan AfterRenderDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Remote desktop clients read the clipboard at once to sync it to the remote machine, and
    /// the remote side pastes a little later. Restoring too soon could sync the old clipboard
    /// over before the paste runs there, so give them longer.
    /// </summary>
    private static readonly TimeSpan RemoteClientDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Some remote clients (Shadow) read the clipboard as soon as it changes and send it over;
    /// a Ctrl+V sent at the same moment reaches the remote first and pastes what was there before.
    /// So for remote clients Scribe waits this long for the read before pressing Ctrl+V. Clients
    /// that fetch only when the remote side pastes (mstsc) never read early and get Ctrl+V after it.
    /// </summary>
    private static readonly TimeSpan RemoteSyncWait = TimeSpan.FromSeconds(1);

    /// <summary>After an early read, time for the text to arrive on the remote machine.</summary>
    private static readonly TimeSpan RemoteSyncMargin = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> RemoteClients = new(StringComparer.OrdinalIgnoreCase)
    {
        "mstsc", "msrdc", "Windows365", "wfica32", "CDViewer", "ShadowPCDisplay", "Shadow", "vmconnect", "parsecd",
    };

    private const int MaxSnapshotBytes = 64 * 1024 * 1024;

    private readonly SynchronizationContext _ui;
    private readonly OwnerWindow _owner;

    public ClipboardTextInjector(SynchronizationContext ui)
    {
        _ui = ui;
        _owner = new OwnerWindow();
    }

    public long CurrentTarget()
    {
        IntPtr window = GetForegroundWindow();
        return window == IntPtr.Zero ? 0 : GetAncestor(window, GA_ROOT).ToInt64();
    }

    // Called on the transcription worker.
    public void Insert(string text)
    {
        Keyboard.WaitForModifierRelease(TimeSpan.FromSeconds(1));
        bool remote = IsRemoteClientInFront();

        List<(uint Format, byte[] Data)>? saved = null;
        ManualResetEventSlim? rendered = null;
        bool offered = false;

        _ui.Send(_ =>
        {
            saved = Snapshot();
            if (saved is null) return;

            rendered = OfferText(text, visibleToMonitors: remote);
            if (rendered is null)
            {
                Restore(saved);
                return;
            }
            offered = true;
        }, null);

        if (!offered)
        {
            Log.Info("Clipboard busy or too large, typing the text instead");
            Keyboard.TypeUnicode(text);
            return;
        }

        var offeredAt = System.Diagnostics.Stopwatch.StartNew();
        bool readEarly = remote && rendered!.Wait(RemoteSyncWait);
        if (readEarly)
        {
            // The client took the text to sync it. Ctrl+V travels faster than clipboard data, so
            // give the remote side a moment to receive it before pasting there.
            Log.Info($"Remote client: clipboard read by {_owner.Reader} after {offeredAt.ElapsedMilliseconds} ms, pasting");
            Thread.Sleep(RemoteSyncMargin);
        }

        _ui.Send(_ =>
        {
            try
            {
                Keyboard.SendCtrlV();
            }
            catch
            {
                _owner.Withdraw();
                Restore(saved!);
                throw;
            }
        }, null);

        bool wasRead = rendered!.Wait(RenderTimeout);
        if (remote && !readEarly)
            Log.Info(wasRead
                ? $"Remote client: clipboard read by {_owner.Reader} after {offeredAt.ElapsedMilliseconds} ms, only after Ctrl+V"
                : "Remote client: clipboard not read");
        if (wasRead) Thread.Sleep(remote ? RemoteClientDelay : AfterRenderDelay);

        _ui.Send(_ =>
        {
            if (!wasRead)
            {
                // Nobody has read the dictation yet. Restoring now would hand the old clipboard
                // to whoever reads it late, so leave the dictation there instead.
                Log.Warn("The target app did not read the clipboard in time; leaving the dictation on it");
                return;
            }
            if (!_owner.StillOwnsClipboard)
            {
                Log.Info("Clipboard changed after paste, not restoring");
                return;
            }
            if (!Restore(saved!))
                Log.Warn("Could not restore the clipboard");
        }, null);
    }

    private static bool IsRemoteClientInFront()
    {
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            if (pid == 0) return false;
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return RemoteClients.Contains(process.ProcessName);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Called on the transcription worker, after the paste it corrects: input events keep their order.
    public void DeleteBack(int count)
    {
        if (count <= 0) return;
        Keyboard.WaitForModifierRelease(TimeSpan.FromSeconds(1));
        Keyboard.SendBackspaces(count);
    }

    // Called on the transcription worker, so it lands after any text still being pasted.
    public void DeleteWord()
    {
        Keyboard.WaitForModifierRelease(TimeSpan.FromSeconds(1));
        Keyboard.SendCtrlBackspace();
    }

    // Called on the transcription worker, so the message is complete before it is sent.
    public void PressEnter()
    {
        Keyboard.WaitForModifierRelease(TimeSpan.FromSeconds(1));
        Keyboard.SendEnter();
    }

    public void CopyToClipboard(string text)
    {
        _ui.Send(_ =>
        {
            if (!Open()) return;
            try
            {
                EmptyClipboard();
                Put(CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));
                PutExclusionMarkers();
            }
            finally
            {
                CloseClipboard();
            }
        }, null);
    }

    /// <param name="visibleToMonitors">
    /// For remote desktop clients: they watch the clipboard like a clipboard manager and may skip
    /// text marked for exclusion from monitors, so then only history and cloud upload are excluded.
    /// </param>
    private ManualResetEventSlim? OfferText(string text, bool visibleToMonitors)
    {
        if (!Open()) return null;
        try
        {
            EmptyClipboard(); // sends WM_DESTROYCLIPBOARD to the previous owner
            var rendered = _owner.Promise(text);
            // With a null handle SetClipboardData returns null too, so success is checked by
            // asking whether the format is now on the clipboard.
            SetClipboardData(CF_UNICODETEXT, IntPtr.Zero);
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                _owner.Withdraw();
                return null;
            }
            PutExclusionMarkers(visibleToMonitors);
            return rendered;
        }
        finally
        {
            CloseClipboard();
        }
    }

    // Keep dictations out of Windows clipboard history (Win+V), cloud clipboard and clipboard managers.
    private static void PutExclusionMarkers(bool visibleToMonitors = false)
    {
        if (!visibleToMonitors)
            Put(RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"), [0]);
        Put(RegisterClipboardFormat("CanIncludeInClipboardHistory"), BitConverter.GetBytes(0));
        Put(RegisterClipboardFormat("CanUploadToCloudClipboard"), BitConverter.GetBytes(0));
    }

    private List<(uint, byte[])>? Snapshot()
    {
        if (!Open()) return null;
        try
        {
            var formats = new List<(uint, byte[])>();
            long total = 0;
            uint format = 0;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                if (IsHandleFormat(format)) continue;

                IntPtr handle = GetClipboardData(format);
                if (handle == IntPtr.Zero) continue;

                long size = (long)GlobalSize(handle);
                if (size == 0) continue;
                total += size;
                if (total > MaxSnapshotBytes)
                {
                    // Typing leaves the clipboard alone; better than losing a large copy.
                    Log.Info("Clipboard too large to preserve");
                    return null;
                }

                IntPtr source = GlobalLock(handle);
                if (source == IntPtr.Zero) continue;
                try
                {
                    var bytes = new byte[size];
                    Marshal.Copy(source, bytes, 0, (int)size);
                    formats.Add((format, bytes));
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            return formats;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private bool Restore(List<(uint Format, byte[] Data)> saved)
    {
        if (!Open()) return false;
        try
        {
            EmptyClipboard();
            foreach (var (format, data) in saved)
                Put(format, data);
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    // Must be called while the clipboard is open (or inside WM_RENDERFORMAT).
    // On success the clipboard owns the memory.
    private static bool Put(uint format, byte[] data)
    {
        IntPtr memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (memory == IntPtr.Zero) return false;

        IntPtr target = GlobalLock(memory);
        if (target == IntPtr.Zero)
        {
            GlobalFree(memory);
            return false;
        }
        Marshal.Copy(data, 0, target, data.Length);
        GlobalUnlock(memory);

        if (SetClipboardData(format, memory) != IntPtr.Zero) return true;
        GlobalFree(memory);
        return false;
    }

    private bool Open()
    {
        // Another app may hold the clipboard for a moment.
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (OpenClipboard(_owner.Handle)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    public void Dispose() => _owner.DestroyHandle();

    // GDI handles, metafile handles and private data are not HGLOBAL memory and cannot be copied
    // as bytes. Windows synthesizes CF_BITMAP from CF_DIB, so images still survive.
    private static bool IsHandleFormat(uint format) =>
        format is CF_BITMAP or CF_METAFILEPICT or CF_PALETTE or CF_ENHMETAFILE
            or CF_OWNERDISPLAY or CF_DSPBITMAP or CF_DSPMETAFILEPICT or CF_DSPENHMETAFILE
        || format is >= CF_PRIVATEFIRST and <= CF_GDIOBJLAST;

    /// <summary>
    /// Message-only window that owns the clipboard while pasting and hands over the promised
    /// text on WM_RENDERFORMAT. Lives on the UI thread; all members are used only there.
    /// </summary>
    private sealed class OwnerWindow : NativeWindow
    {
        private const int WM_RENDERFORMAT = 0x0305;
        private const int WM_RENDERALLFORMATS = 0x0306;
        private const int WM_DESTROYCLIPBOARD = 0x0307;

        private string? _promised;
        private ManualResetEventSlim? _rendered;
        private bool _owns;

        public OwnerWindow()
        {
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) /* HWND_MESSAGE */ });
        }

        public bool StillOwnsClipboard => _owns && GetClipboardOwner() == Handle;

        /// <summary>Process that first read the promised text (for the log), or "unknown".</summary>
        public string Reader { get; private set; } = "unknown";

        public ManualResetEventSlim Promise(string text)
        {
            Reader = "unknown";
            _promised = text;
            _rendered = new ManualResetEventSlim(false);
            _owns = true;
            return _rendered;
        }

        public void Withdraw()
        {
            _promised = null;
            _owns = false;
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_RENDERFORMAT when (uint)m.WParam.ToInt64() == CF_UNICODETEXT:
                    // The requesting app has the clipboard open: set the data without opening it.
                    Render();
                    return;

                case WM_RENDERALLFORMATS:
                    // We are closing while still owning a promise: render it so it is not lost.
                    if (_promised is not null && OpenClipboard(Handle))
                    {
                        try
                        {
                            if (GetClipboardOwner() == Handle) Render();
                        }
                        finally
                        {
                            CloseClipboard();
                        }
                    }
                    return;

                case WM_DESTROYCLIPBOARD:
                    // Someone (us restoring, or the user copying) emptied the clipboard.
                    _owns = false;
                    _promised = null;
                    return;
            }
            base.WndProc(ref m);
        }

        private void Render()
        {
            if (_promised is null) return;
            Put(CF_UNICODETEXT, Encoding.Unicode.GetBytes(_promised + "\0"));
            if (_rendered is { IsSet: false }) Reader = ProcessHoldingClipboard();
            _rendered?.Set();
        }

        private static string ProcessHoldingClipboard()
        {
            try
            {
                GetWindowThreadProcessId(GetOpenClipboardWindow(), out uint pid);
                if (pid == 0) return "unknown";
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                return process.ProcessName;
            }
            catch (Exception)
            {
                return "unknown";
            }
        }
    }

    private const uint CF_BITMAP = 2;
    private const uint CF_METAFILEPICT = 3;
    private const uint CF_PALETTE = 9;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_ENHMETAFILE = 14;
    private const uint CF_OWNERDISPLAY = 0x80;
    private const uint CF_DSPBITMAP = 0x82;
    private const uint CF_DSPMETAFILEPICT = 0x83;
    private const uint CF_DSPENHMETAFILE = 0x8E;
    private const uint CF_PRIVATEFIRST = 0x200;
    private const uint CF_GDIOBJLAST = 0x3FF;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GA_ROOT = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern IntPtr GetOpenClipboardWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}
