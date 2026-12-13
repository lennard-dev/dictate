namespace Scribe.Core.Settings;

public enum TriggerKind
{
    Mouse,
    Key,
}

/// <summary>
/// The button that starts dictation. For <see cref="TriggerKind.Mouse"/> the code is 1 = Mouse 4
/// (side button "Back"), 2 = Mouse 5 (side button "Forward"), 3 = middle button. For
/// <see cref="TriggerKind.Key"/> it is a Windows virtual-key code with left/right distinguished
/// (e.g. 0xA3 Right Ctrl), as low-level keyboard hooks report it.
/// </summary>
public sealed record TriggerBinding(TriggerKind Kind, int Code)
{
    public const int MouseXButton1 = 1;
    public const int MouseXButton2 = 2;
    public const int MouseMiddle = 3;

    public static TriggerBinding Mouse4 { get; } = new(TriggerKind.Mouse, MouseXButton1);
    public static TriggerBinding Mouse5 { get; } = new(TriggerKind.Mouse, MouseXButton2);
    public static TriggerBinding MiddleMouse { get; } = new(TriggerKind.Mouse, MouseMiddle);

    public static TriggerBinding Key(int virtualKey) => new(TriggerKind.Key, virtualKey);

    /// <summary>Null when the binding can be used, otherwise why not (for the settings window).</summary>
    public static string? Validate(TriggerBinding binding) => binding.Kind switch
    {
        TriggerKind.Mouse => binding.Code is MouseXButton1 or MouseXButton2 or MouseMiddle
            ? null
            : "Use a side button or the middle button. Left and right click are needed for clicking.",
        TriggerKind.Key => ValidateKey(binding.Code),
        _ => "Unknown kind of button.",
    };

    private static string? ValidateKey(int vk)
    {
        if (vk is <= 0 or > 0xFE)
            return "That key cannot be used.";
        if (vk == 0x1B)
            return "Escape is used to cancel a recording.";
        if (vk is >= 0x01 and <= 0x06)
            return "That is a mouse button, not a key.";
        if (vk is 0x10 or 0x11 or 0x12)
            return "That key cannot be used."; // generic Shift/Ctrl/Alt: hooks only report left/right
        if (IsTypingKey(vk))
            return "You type with that key. Pick one you don't type with, like F13, Right Ctrl or Caps Lock.";
        return null;
    }

    // Keys that produce text or edit it: binding them would break normal typing.
    private static bool IsTypingKey(int vk) =>
        vk is 0x08 or 0x09 or 0x0D or 0x20           // Backspace, Tab, Enter, Space
        or >= 0x30 and <= 0x39                        // 0-9
        or >= 0x41 and <= 0x5A                        // A-Z
        or >= 0xBA and <= 0xC0                        // ; = , - . / `
        or >= 0xDB and <= 0xDF                        // [ \ ] ' and OEM_8
        or 0xE2;                                      // < > on German keyboards
}
