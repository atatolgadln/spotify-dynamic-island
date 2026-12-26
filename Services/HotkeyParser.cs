using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SpotifyDynamicIsland.Services;

/// <summary>
/// Parses global hotkey strings such as <c>Alt+D</c>, <c>Ctrl+Alt+S</c> or
/// <c>Ctrl+Shift+D</c> into the <c>modifiers</c> + <c>vk</c> arguments expected by
/// Win32 <c>RegisterHotKey</c>.
///
/// Modifier names accepted: Alt, Ctrl(Control), Shift, Win(Windows/Meta).
/// Key names accepted: a single letter/digit, F1..F24, Esc, Space, Enter, Tab,
/// Backspace, Delete, Insert, Home, End, PageUp, PageDown and the arrow keys.
///
/// The returned <c>modifiers</c> always includes <c>MOD_NOREPEAT</c> so holding
/// the hotkey does not repeat, matching the app's existing behaviour.
/// </summary>
public static class HotkeyParser
{
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    public static bool TryParse(string? input, out uint modifiers, out uint vk, out string normalized)
    {
        modifiers = 0;
        vk = 0;
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var parts = input.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        string keyToken = parts[^1];
        var modifierTokens = parts.AsSpan(0, parts.Length - 1);

        uint mod = 0;
        var names = new List<string>();
        foreach (var token in modifierTokens)
        {
            var upper = token.ToUpper(CultureInfo.InvariantCulture);
            switch (upper)
            {
                case "ALT":
                    mod |= MOD_ALT;
                    names.Add("Alt");
                    break;
                case "CTRL":
                case "CONTROL":
                    mod |= MOD_CONTROL;
                    names.Add("Ctrl");
                    break;
                case "SHIFT":
                    mod |= MOD_SHIFT;
                    names.Add("Shift");
                    break;
                case "WIN":
                case "WINDOWS":
                case "META":
                    mod |= MOD_WIN;
                    names.Add("Win");
                    break;
                default:
                    return false; // Unknown modifier.
            }
        }

        if (!TryParseKey(keyToken, out uint keyVk, out string keyDisplay))
        {
            return false;
        }

        modifiers = mod | MOD_NOREPEAT;
        vk = keyVk;
        names.Add(keyDisplay);
        normalized = string.Join("+", names);
        return true;
    }

    private static bool TryParseKey(string token, out uint vk, out string display)
    {
        vk = 0;
        display = string.Empty;

        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var upper = token.ToUpper(CultureInfo.InvariantCulture);

        // Single printable key: letter or digit (their ASCII codes double as virtual keys).
        if (upper.Length == 1)
        {
            var c = upper[0];
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                vk = (uint)c;
                display = c.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            return false;
        }

        // Function keys F1..F24.
        if (upper.StartsWith("F", StringComparison.Ordinal) && upper.Length is >= 2 and <= 3 &&
            int.TryParse(upper.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24)
        {
            vk = (uint)(0x70 + f - 1);
            display = $"F{f}";
            return true;
        }

        switch (upper)
        {
            case "ESCAPE" or "ESC":
                vk = 0x1B;
                display = "Esc";
                return true;
            case "SPACE":
                vk = 0x20;
                display = "Space";
                return true;
            case "ENTER" or "RETURN":
                vk = 0x0D;
                display = "Enter";
                return true;
            case "TAB":
                vk = 0x09;
                display = "Tab";
                return true;
            case "BACK" or "BACKSPACE":
                vk = 0x08;
                display = "Backspace";
                return true;
            case "DELETE" or "DEL":
                vk = 0x2E;
                display = "Delete";
                return true;
            case "INSERT" or "INS":
                vk = 0x2D;
                display = "Insert";
                return true;
            case "HOME":
                vk = 0x24;
                display = "Home";
                return true;
            case "END":
                vk = 0x23;
                display = "End";
                return true;
            case "PAGEUP" or "PGUP":
                vk = 0x21;
                display = "PageUp";
                return true;
            case "PAGEDOWN" or "PGDN":
                vk = 0x22;
                display = "PageDown";
                return true;
            case "LEFT":
                vk = 0x25;
                display = "Left";
                return true;
            case "UP":
                vk = 0x26;
                display = "Up";
                return true;
            case "RIGHT":
                vk = 0x27;
                display = "Right";
                return true;
            case "DOWN":
                vk = 0x28;
                display = "Down";
                return true;
            default:
                return false;
        }
    }
}
