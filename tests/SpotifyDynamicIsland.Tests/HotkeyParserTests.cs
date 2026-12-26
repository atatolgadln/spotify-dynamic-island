using Xunit;
using SpotifyDynamicIsland.Services;
using static SpotifyDynamicIsland.Services.HotkeyParser;

namespace SpotifyDynamicIsland.Tests;

public class HotkeyParserTests
{
    [Fact]
    public void TryParse_AltD_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Alt+D", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_ALT | MOD_NOREPEAT, modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("Alt+D", normalized);
    }

    [Fact]
    public void TryParse_CtrlAltS_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Ctrl+Alt+S", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_ALT | MOD_CONTROL | MOD_NOREPEAT, modifiers);
        Assert.Equal((uint)'S', vk);
        Assert.Equal("Ctrl+Alt+S", normalized);
    }

    [Fact]
    public void TryParse_ShiftF1_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Shift+F1", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_SHIFT | MOD_NOREPEAT, modifiers);
        Assert.Equal(0x70u, vk);
        Assert.Equal("Shift+F1", normalized);
    }

    [Fact]
    public void TryParse_Invalid_ReturnsFalse()
    {
        var result = HotkeyParser.TryParse("Invalid+Key", out _, out _, out _);
        Assert.False(result);
    }

    [Fact]
    public void TryParse_Empty_ReturnsFalse()
    {
        var result = HotkeyParser.TryParse(string.Empty, out _, out _, out _);
        Assert.False(result);
    }

    [Fact]
    public void TryParse_CtrlSpace_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Ctrl+Space", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_CONTROL | MOD_NOREPEAT, modifiers);
        Assert.Equal(0x20u, vk);
        Assert.Equal("Ctrl+Space", normalized);
    }

    [Fact]
    public void TryParse_CtrlEnter_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Ctrl+Enter", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_CONTROL | MOD_NOREPEAT, modifiers);
        Assert.Equal(0x0Du, vk);
        Assert.Equal("Ctrl+Enter", normalized);
    }

    [Fact]
    public void TryParse_WinEsc_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Win+Esc", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_WIN | MOD_NOREPEAT, modifiers);
        Assert.Equal(0x1Bu, vk);
        Assert.Equal("Win+Esc", normalized);
    }

    [Fact]
    public void TryParse_CtrlShiftD_ReturnsTrue()
    {
        var result = HotkeyParser.TryParse("Ctrl+Shift+D", out uint modifiers, out uint vk, out string normalized);

        Assert.True(result);
        Assert.Equal(MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, modifiers);
        Assert.Equal((uint)'D', vk);
        Assert.Equal("Ctrl+Shift+D", normalized);
    }

    [Fact]
    public void TryParse_ConservesNoRepeatFlag()
    {
        var result = HotkeyParser.TryParse("Alt+D", out uint modifiers, out _, out _);

        Assert.True(result);
        Assert.Equal(MOD_NOREPEAT, modifiers & MOD_NOREPEAT);
    }
}
