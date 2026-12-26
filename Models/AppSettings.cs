namespace SpotifyDynamicIsland.Models;

public sealed class AppSettings
{
    public bool SpotifyOnly { get; set; } = true;
    public bool ShowLyricsInCollapsed { get; set; } = true;
    public bool ShowLyricsInExpanded { get; set; } = true;
    public bool AutoHideWhenPaused { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public int MonitorIndex { get; set; } = 0;
    public int LyricsOffsetMs { get; set; } = 0;

    /// <summary>Global show/hide hotkey (e.g. "Alt+D", "Ctrl+Alt+S", "Ctrl+Shift+D").</summary>
    public string Hotkey { get; set; } = "Alt+D";

    /// <summary>Pill visual scale presets: Small 0.85, Normal 1.0, Large 1.15.</summary>
    public double PillScale { get; set; } = 1.0;

    /// <summary>Pill opacity, clamped to 0.70..1.0 by the UI.</summary>
    public double PillOpacity { get; set; } = 1.0;

    /// <summary>When false, skip the NetEase Cloud Music lyrics fallback (LRCLIB only).</summary>
    public bool UseNetEaseFallback { get; set; } = true;

    /// <summary>When true, keep the dynamic island pinned in expanded card mode instead of auto-collapsing to pill.</summary>
    public bool PinExpanded { get; set; } = false;
}
