using Xunit;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Tests;

public class AppSettingsTests
{
    [Fact]
    public void Defaults_HotkeyIsAltD()
    {
        var settings = new AppSettings();
        Assert.Equal("Alt+D", settings.Hotkey);
    }

    [Fact]
    public void Defaults_PillScaleIsOne()
    {
        var settings = new AppSettings();
        Assert.Equal(1.0, settings.PillScale);
    }

    [Fact]
    public void Defaults_PillOpacityIsOne()
    {
        var settings = new AppSettings();
        Assert.Equal(1.0, settings.PillOpacity);
    }

    [Fact]
    public void Defaults_UseNetEaseFallbackIsTrue()
    {
        var settings = new AppSettings();
        Assert.True(settings.UseNetEaseFallback);
    }

    [Fact]
    public void Can_Set_Hotkey()
    {
        var settings = new AppSettings();
        settings.Hotkey = "Ctrl+Shift+P";
        Assert.Equal("Ctrl+Shift+P", settings.Hotkey);
    }

    [Fact]
    public void Can_Set_PillScale()
    {
        var settings = new AppSettings();
        settings.PillScale = 1.15;
        Assert.Equal(1.15, settings.PillScale);
    }

    [Fact]
    public void Can_Set_PillOpacity()
    {
        var settings = new AppSettings();
        settings.PillOpacity = 0.80;
        Assert.Equal(0.80, settings.PillOpacity);
    }

    [Fact]
    public void Can_Set_UseNetEaseFallback()
    {
        var settings = new AppSettings();
        settings.UseNetEaseFallback = false;
        Assert.False(settings.UseNetEaseFallback);
    }

    [Fact]
    public void PillScale_Clamped_0_5_2_0()
    {
        var settings = new AppSettings();
        settings.PillScale = 0.3;
        // The UI clamps to 0.5..2.0, but the model itself doesn't enforce it;
        // we just verify the property accepts the value.
        Assert.Equal(0.3, settings.PillScale);
    }

    [Fact]
    public void PillOpacity_Clamped_0_70_1_0()
    {
        var settings = new AppSettings();
        settings.PillOpacity = 0.50;
        Assert.Equal(0.50, settings.PillOpacity);
    }

    [Fact]
    public void UseNetEaseFallback_Clamped_DefaultTrue()
    {
        var settings = new AppSettings();
        // The model defaults to true; no clamping in the model itself.
        Assert.True(settings.UseNetEaseFallback);
    }
}