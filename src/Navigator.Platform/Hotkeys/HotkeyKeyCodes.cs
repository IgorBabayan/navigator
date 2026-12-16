namespace Navigator.Platform.Hotkeys;

/// <summary>
/// Maps the Avalonia key names stored by the shortcut editor to native key codes: Windows virtual keys and X11
/// keysyms. Returns 0 for keys a global shortcut cannot use.
/// </summary>
internal static class HotkeyKeyCodes
{
    public static uint WindowsVirtualKey(string key)
    {
        if (TryLetter(key, out var letter))
            return letter; // VK_A..VK_Z equal 'A'..'Z'
        if (TryDigit(key, out var digit))
            return (uint)('0' + digit);
        if (TryNumbered(key, "NumPad", 0, 9, out var pad))
            return 0x60 + pad;
        if (TryNumbered(key, "F", 1, 24, out var function))
            return 0x70 + function - 1;
        return key switch
        {
            "Space" => 0x20,
            "Enter" or "Return" => 0x0D,
            "Escape" => 0x1B,
            "Tab" => 0x09,
            "Back" => 0x08,
            "Delete" => 0x2E,
            "Insert" => 0x2D,
            "Home" => 0x24,
            "End" => 0x23,
            "PageUp" or "Prior" => 0x21,
            "PageDown" or "Next" => 0x22,
            "Left" => 0x25,
            "Up" => 0x26,
            "Right" => 0x27,
            "Down" => 0x28,
            "Pause" => 0x13,
            "OemSemicolon" => 0xBA,
            "OemPlus" => 0xBB,
            "OemComma" => 0xBC,
            "OemMinus" => 0xBD,
            "OemPeriod" => 0xBE,
            "OemQuestion" => 0xBF,
            "OemTilde" => 0xC0,
            "OemOpenBrackets" => 0xDB,
            "OemBackslash" or "OemPipe" => 0xDC,
            "OemCloseBrackets" => 0xDD,
            "OemQuotes" => 0xDE,
            _ => 0,
        };
    }

    public static uint X11Keysym(string key)
    {
        if (TryLetter(key, out var letter))
            return letter + 0x20; // lower-case Latin keysyms; the grab is by key code so the active layout does not matter
        if (TryDigit(key, out var digit))
            return (uint)('0' + digit);
        if (TryNumbered(key, "NumPad", 0, 9, out var pad))
            return 0xFFB0 + pad;
        if (TryNumbered(key, "F", 1, 24, out var function))
            return 0xFFBE + function - 1;
        return key switch
        {
            "Space" => 0x20,
            "Enter" or "Return" => 0xFF0D,
            "Escape" => 0xFF1B,
            "Tab" => 0xFF09,
            "Back" => 0xFF08,
            "Delete" => 0xFFFF,
            "Insert" => 0xFF63,
            "Home" => 0xFF50,
            "End" => 0xFF57,
            "PageUp" or "Prior" => 0xFF55,
            "PageDown" or "Next" => 0xFF56,
            "Left" => 0xFF51,
            "Up" => 0xFF52,
            "Right" => 0xFF53,
            "Down" => 0xFF54,
            "Pause" => 0xFF13,
            "OemSemicolon" => 0x3B,
            "OemPlus" => 0x3D,
            "OemComma" => 0x2C,
            "OemMinus" => 0x2D,
            "OemPeriod" => 0x2E,
            "OemQuestion" => 0x2F,
            "OemTilde" => 0x60,
            "OemOpenBrackets" => 0x5B,
            "OemBackslash" or "OemPipe" => 0x5C,
            "OemCloseBrackets" => 0x5D,
            "OemQuotes" => 0x27,
            _ => 0,
        };
    }

    private static bool TryLetter(string key, out uint letter)
    {
        letter = key.Length == 1 && char.IsAsciiLetterUpper(key[0]) ? key[0] : 0u;
        return letter != 0;
    }

    private static bool TryDigit(string key, out int digit)
    {
        digit = key.Length == 2 && key[0] == 'D' && char.IsAsciiDigit(key[1]) ? key[1] - '0' : -1;
        return digit >= 0;
    }

    private static bool TryNumbered(string key, string prefix, int min, int max, out uint number)
    {
        number = 0;
        if (key.Length <= prefix.Length || !key.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(key.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            || value < min || value > max)
            return false;
        number = (uint)value;
        return true;
    }
}
