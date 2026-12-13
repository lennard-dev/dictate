using Scribe.Core.Settings;

namespace Scribe.App.Input;

/// <summary>Human names for trigger buttons, in English regardless of keyboard layout.</summary>
internal static class TriggerNames
{
    public static string Describe(TriggerBinding binding) => binding.Kind switch
    {
        TriggerKind.Mouse => binding.Code switch
        {
            TriggerBinding.MouseXButton1 => "Mouse 4",
            TriggerBinding.MouseXButton2 => "Mouse 5",
            TriggerBinding.MouseMiddle => "Middle mouse button",
            _ => "Mouse button",
        },
        _ => KeyName(binding.Code),
    };

    public static string KeyName(int vk) => vk switch
    {
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        >= 0x60 and <= 0x69 => $"Numpad {vk - 0x60}",
        0x14 => "Caps Lock",
        0x91 => "Scroll Lock",
        0x90 => "Num Lock",
        0x13 => "Pause",
        0x2C => "Print Screen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "Page Up",
        0x22 => "Page Down",
        0x25 => "Left arrow",
        0x26 => "Up arrow",
        0x27 => "Right arrow",
        0x28 => "Down arrow",
        0xA0 => "Left Shift",
        0xA1 => "Right Shift",
        0xA2 => "Left Ctrl",
        0xA3 => "Right Ctrl",
        0xA4 => "Left Alt",
        0xA5 => "Right Alt",
        0x5B => "Left Windows",
        0x5C => "Right Windows",
        0x5D => "Menu key",
        0x6A => "Numpad *",
        0x6B => "Numpad +",
        0x6D => "Numpad -",
        0x6E => "Numpad ,",
        0x6F => "Numpad /",
        0xA6 => "Browser Back",
        0xA7 => "Browser Forward",
        0xA8 => "Browser Refresh",
        0xA9 => "Browser Stop",
        0xAA => "Browser Search",
        0xAB => "Browser Favorites",
        0xAC => "Browser Home",
        0xAD => "Mute",
        0xAE => "Volume down",
        0xAF => "Volume up",
        0xB0 => "Next track",
        0xB1 => "Previous track",
        0xB3 => "Play/Pause",
        _ => $"Key {vk:X2}",
    };
}
