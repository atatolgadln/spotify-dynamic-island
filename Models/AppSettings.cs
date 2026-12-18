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
}
