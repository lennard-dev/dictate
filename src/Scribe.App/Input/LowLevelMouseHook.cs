using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Scribe.App.Input;

/// <summary>
/// Global WH_MOUSE_LL hook that reports the side buttons and the middle button (codes as in
/// TriggerBinding: 1 = Mouse 4, 2 = Mouse 5, 3 = middle) to a handler that decides whether the
/// event is swallowed (so the browser does not also navigate Back/Forward). Left/right clicks
/// and movement are passed on untouched. Injected (synthetic) events are ignored.
/// Must be created on a thread with a message loop (the WinForms UI thread).
/// Windows silently removes hooks whose callback is slow, so handlers must
/// return immediately and push real work elsewhere.
/// </summary>
internal sealed class LowLevelMouseHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const uint LLMHF_INJECTED = 0x00000001;

    private readonly Func<int, bool, bool> _onButton;
    private readonly HookProc _proc; // keep a reference so the GC does not collect the delegate
    private IntPtr _hook;

    /// <param name="onButton">(button code, is down) on the hook thread; return true to swallow the event.</param>
    public LowLevelMouseHook(Func<int, bool, bool> onButton)
    {
        _onButton = onButton;
        _proc = Callback;
        using var module = Process.GetCurrentProcess().MainModule!;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(module.ModuleName), 0);
        if (_hook == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookEx(WH_MOUSE_LL) failed");
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int message = wParam.ToInt32();
            if (message is WM_XBUTTONDOWN or WM_XBUTTONUP or WM_MBUTTONDOWN or WM_MBUTTONUP)
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if ((data.flags & LLMHF_INJECTED) == 0)
                {
                    int button = message is WM_MBUTTONDOWN or WM_MBUTTONUP ? 3 : (int)(data.mouseData >> 16);
                    bool down = message is WM_XBUTTONDOWN or WM_MBUTTONDOWN;
                    if (button is >= 1 and <= 3 && _onButton(button, down))
                        return 1;
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);
}
