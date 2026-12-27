using System;
using System.IO;
using Xunit;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Tests;

public class AppSettingsTests
{
    [Fact]
    public void Defaults_HaveExpectedValues()
    {
        var settings = new AppSettings();

        Assert.True(settings.SpotifyOnly);
        Assert.True(settings.ShowLyricsInCollapsed);
        Assert.True(settings.ShowLyricsInExpanded);
        Assert.False(settings.AutoHideWhenPaused);
        Assert.False(settings.StartWithWindows);
        Assert.Equal(0, settings.MonitorIndex);
        Assert.Equal(0, settings.LyricsOffsetMs);
        Assert.Equal("Alt+D", settings.Hotkey);
        Assert.Equal(1.0, settings.PillScale);
        Assert.Equal(1.0, settings.PillOpacity);
        Assert.True(settings.UseNetEaseFallback);
        Assert.False(settings.PinExpanded);
    }

    [Fact]
    public void Properties_CanBeSetAndRead()
    {
        var settings = new AppSettings
        {
            SpotifyOnly = false,
            ShowLyricsInCollapsed = false,
            ShowLyricsInExpanded = false,
            AutoHideWhenPaused = true,
            StartWithWindows = true,
            MonitorIndex = 2,
            LyricsOffsetMs = 250,
            Hotkey = "Ctrl+Shift+D",
            PillScale = 1.15,
            PillOpacity = 0.80,
            UseNetEaseFallback = false,
            PinExpanded = true,
        };

        Assert.False(settings.SpotifyOnly);
        Assert.False(settings.ShowLyricsInCollapsed);
        Assert.False(settings.ShowLyricsInExpanded);
        Assert.True(settings.AutoHideWhenPaused);
        Assert.True(settings.StartWithWindows);
        Assert.Equal(2, settings.MonitorIndex);
        Assert.Equal(250, settings.LyricsOffsetMs);
        Assert.Equal("Ctrl+Shift+D", settings.Hotkey);
        Assert.Equal(1.15, settings.PillScale);
        Assert.Equal(0.80, settings.PillOpacity);
        Assert.False(settings.UseNetEaseFallback);
        Assert.True(settings.PinExpanded);
    }

    [Fact]
    public void RoundTrip_ThroughSettingsService_PreservesAllValues()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"SpotifyDynamicIsland.Tests-{Guid.NewGuid()}.json");
        try
        {
            var service = new SettingsService(tempPath);

            var original = new AppSettings
            {
                SpotifyOnly = false,
                ShowLyricsInCollapsed = false,
                ShowLyricsInExpanded = true,
                AutoHideWhenPaused = true,
                StartWithWindows = true,
                MonitorIndex = 1,
                LyricsOffsetMs = -250,
                Hotkey = "Ctrl+Alt+S",
                PillScale = 0.85,
                PillOpacity = 0.70,
                UseNetEaseFallback = false,
                PinExpanded = true,
            };

            service.Save(original);

            var loaded = service.Load();

            Assert.Equal(original.SpotifyOnly, loaded.SpotifyOnly);
            Assert.Equal(original.ShowLyricsInCollapsed, loaded.ShowLyricsInCollapsed);
            Assert.Equal(original.ShowLyricsInExpanded, loaded.ShowLyricsInExpanded);
            Assert.Equal(original.AutoHideWhenPaused, loaded.AutoHideWhenPaused);
            Assert.Equal(original.StartWithWindows, loaded.StartWithWindows);
            Assert.Equal(original.MonitorIndex, loaded.MonitorIndex);
            Assert.Equal(original.LyricsOffsetMs, loaded.LyricsOffsetMs);
            Assert.Equal(original.Hotkey, loaded.Hotkey);
            Assert.Equal(original.PillScale, loaded.PillScale);
            Assert.Equal(original.PillOpacity, loaded.PillOpacity);
            Assert.Equal(original.UseNetEaseFallback, loaded.UseNetEaseFallback);
            Assert.Equal(original.PinExpanded, loaded.PinExpanded);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void MissingSettingsFile_ReturnsDefaults()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"SpotifyDynamicIsland.Tests-{Guid.NewGuid()}.json");
        try
        {
            var service = new SettingsService(tempPath);
            var loaded = service.Load();

            Assert.NotNull(loaded);
            Assert.True(loaded.SpotifyOnly);
            Assert.True(loaded.ShowLyricsInCollapsed);
            Assert.True(loaded.ShowLyricsInExpanded);
            Assert.False(loaded.AutoHideWhenPaused);
            Assert.False(loaded.StartWithWindows);
            Assert.Equal(0, loaded.MonitorIndex);
            Assert.Equal(0, loaded.LyricsOffsetMs);
            Assert.Equal("Alt+D", loaded.Hotkey);
            Assert.Equal(1.0, loaded.PillScale);
            Assert.Equal(1.0, loaded.PillOpacity);
            Assert.True(loaded.UseNetEaseFallback);
            Assert.False(loaded.PinExpanded);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
