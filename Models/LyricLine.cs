namespace SpotifyDynamicIsland.Models;

public readonly record struct LyricLine(TimeSpan Timestamp, string Text);

public sealed class LyricsResult
{
    public bool HasSyncedLyrics => Lines.Count > 0;
    public IReadOnlyList<LyricLine> Lines { get; init; } = Array.Empty<LyricLine>();
    public string? PlainLyrics { get; init; }
    public bool FromCache { get; init; }
}
