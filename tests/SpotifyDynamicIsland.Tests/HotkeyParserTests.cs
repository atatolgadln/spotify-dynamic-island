using Xunit;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Tests;

public class HotkeyParserTests
{
    private const uint MOD_NOREPEAT = 0x4000;

    [Fact]
    public void TryParse_Null_ReturnsFalse()
    {
        Assert.False(HotkeyParser.TryParse(null, out _, out _, out _));
    }

    [Fact]
    public void TryParse_Empty_ReturnsFalse()
    {
        Assert.False(HotkeyParser.TryParse(string.Empty, out _, out _, out _));
    }

    [Fact]
    public void TryParse_WhitespaceOnly_ReturnsFalse()
    {
        Assert.False(HotkeyParser.TryParse("   ", out _, out _, out _));
    }

    [Fact]
    public void TryParse_AltD_Parsed()
    {
        Assert.True(HotkeyParser.TryParse("Alt+D", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0001 | MOD_NOREPEAT), modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("Alt+D", normalized);
    }

    [Fact]
    public void TryParse_CtrlAltS_Parsed()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Alt+S", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0002 | 0x0001 | MOD_NOREPEAT), modifiers);
        Assert.Equal((uint)'S', vk);
        Assert.Equal("Ctrl+Alt+S", normalized);
    }

    [Fact]
    public void TryParse_CtrlShiftD_Parsed()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+D", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0002 | 0x0004 | MOD_NOREPEAT), modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("Ctrl+Shift+D", normalized);
    }

    [Fact]
    public void TryParse_WinF1_Parsed()
    {
        Assert.True(HotkeyParser.TryParse("Win+F1", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0008 | MOD_NOREPEAT), modifiers);
        Assert.Equal(0x70u, vk);
        Assert.Equal("Win+F1", normalized);
    }

    [Fact]
    public void TryParse_CtrlEsc_Parsed()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Esc", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0002 | MOD_NOREPEAT), modifiers);
        Assert.Equal(0x1Bu, vk);
        Assert.Equal("Ctrl+Esc", normalized);
    }

    [Fact]
    public void TryParse_ShiftF12_Parsed()
    {
        Assert.True(HotkeyParser.TryParse("Shift+F12", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0004 | MOD_NOREPEAT), modifiers);
        Assert.Equal(0x7Bu, vk);
        Assert.Equal("Shift+F12", normalized);
    }

    [Fact]
    public void TryParse_SingleKey_NoModifier()
    {
        Assert.True(HotkeyParser.TryParse("D", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal(MOD_NOREPEAT, modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("D", normalized);
    }

    [Fact]
    public void TryParse_CaseInsensitive()
    {
        Assert.True(HotkeyParser.TryParse("alt+d", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0001 | MOD_NOREPEAT), modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("Alt+D", normalized);

        Assert.True(HotkeyParser.TryParse("CTRL+ALT+S", out uint m2, out uint k2, out string n2));
        Assert.Equal((uint)(0x0002 | 0x0001 | MOD_NOREPEAT), m2);
        Assert.Equal("Ctrl+Alt+S", n2);
    }

    [Fact]
    public void TryParse_UnknownModifier_ReturnsFalse()
    {
        Assert.False(HotkeyParser.TryParse("Foo+D", out _, out _, out _));
        Assert.False(HotkeyParser.TryParse("Alt+UnknownKey", out _, out _, out _));
    }

    [Fact]
    public void TryParse_Meta_IsValidModifier()
    {
        Assert.True(HotkeyParser.TryParse("Meta+D", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0008 | MOD_NOREPEAT), modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("Win+D", normalized);
    }

    [Fact]
    public void TryParse_DigitKey()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+5", out uint modifiers, out uint vk, out string normalized));
        Assert.Equal((uint)(0x0002 | MOD_NOREPEAT), modifiers);
        Assert.Equal((uint)'5', vk);
        Assert.Equal("Ctrl+5", normalized);
    }

}
