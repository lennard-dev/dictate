using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Scribe.App.Output;

/// <summary>Synthetic keyboard input through SendInput. Callable from any thread.</summary>
internal static class Keyboard
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;
    private const ushort VK_BACK = 0x08;
    private const ushort VK_RETURN = 0x0D;

    // Shift, Ctrl, Alt (left/right) and both Windows keys.
    private static readonly int[] Modifiers = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];

    /// <summary>
    /// Waits until the user lets go of Shift/Ctrl/Alt/Win, so a held key does not turn the
    /// paste into a different shortcut (Alt+V, Win+V) or combine with typed characters.
    /// </summary>
    public static void WaitForModifierRelease(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline && Modifiers.Any(vk => (GetAsyncKeyState(vk) & 0x8000) != 0))
            Thread.Sleep(15);
    }

    /// <summary>Presses Backspace <paramref name="count"/> times.</summary>
    public static void SendBackspaces(int count)
    {
        var inputs = new List<INPUT>(count * 2);
        for (int i = 0; i < count; i++)
        {
            inputs.Add(Key(VK_BACK, 0));
            inputs.Add(Key(VK_BACK, KEYEVENTF_KEYUP));
        }
        if (inputs.Count > 0) Send([.. inputs]);
    }

    /// <summary>Ctrl+Backspace: deletes the word before the cursor in almost every editor.</summary>
    public static void SendCtrlBackspace()
    {
        Send(
        [
            Key(VK_CONTROL, 0),
            Key(VK_BACK, 0),
            Key(VK_BACK, KEYEVENTF_KEYUP),
            Key(VK_CONTROL, KEYEVENTF_KEYUP),
        ]);
    }

    public static void SendEnter()
    {
        Send([Key(VK_RETURN, 0), Key(VK_RETURN, KEYEVENTF_KEYUP)]);
    }

    public static void SendCtrlV()
    {
        Send(
        [
            Key(VK_CONTROL, 0),
            Key(VK_V, 0),
            Key(VK_V, KEYEVENTF_KEYUP),
            Key(VK_CONTROL, KEYEVENTF_KEYUP),
        ]);
    }

    /// <summary>
    /// Types text as Unicode key events, for when the clipboard is busy. Slower than paste and
    /// some apps (games, remote desktops) ignore it, so it is the fallback only. Control
    /// characters become spaces: a typed line break would press Enter and could send a
    /// message or run a command line.
    /// </summary>
    public static void TypeUnicode(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char raw in text)
        {
            char c = char.IsControl(raw) ? ' ' : raw;
            inputs.Add(Unicode(c, 0));
            inputs.Add(Unicode(c, KEYEVENTF_KEYUP));
        }
        Send([.. inputs]);
    }

    private static INPUT Key(ushort vk, uint flags) =>
        new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } } };

    private static INPUT Unicode(char c, uint flags) =>
        new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | flags } } };

    private static void Send(INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Windows blocked the input. Dictate cannot type into windows that run as administrator.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    // MOUSEINPUT is the largest member and sets the union size (40-byte INPUT on x64).
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
