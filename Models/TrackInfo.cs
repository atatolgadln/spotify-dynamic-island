using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SpotifyDynamicIsland.Models;

public enum RepeatMode
{
    None = 0,
    List = 1,
    Track = 2
}

public sealed class TrackInfo
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string SourceAppId { get; set; } = string.Empty;
    public string SourceAppName { get; set; } = "Spotify";
    public int SessionCount { get; set; } = 1;
    public int ActiveSessionIndex { get; set; } = 0;
    public bool IsPlaying { get; set; }
    public bool IsShuffleActive { get; set; }
    public RepeatMode RepeatMode { get; set; }
    public bool CanShuffle { get; set; }
    public bool CanRepeat { get; set; }
    public TimeSpan Position { get; set; }
    public TimeSpan Duration { get; set; }
    public DateTimeOffset TimelineUpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public BitmapImage? AlbumArt { get; set; }
    public Color AccentColor { get; set; } = Color.FromRgb(29, 185, 84);
    public AuroraPalette Palette { get; set; } = AuroraPalette.Default;

    public string TrackKey => $"{SourceAppId.Trim().ToLowerInvariant()}||{Artist.Trim().ToLowerInvariant()}||{Title.Trim().ToLowerInvariant()}";

    public TimeSpan GetInterpolatedPosition()
    {
        if (!IsPlaying)
        {
            return Position;
        }

        var elapsed = DateTimeOffset.UtcNow - TimelineUpdatedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        var interpolated = Position + elapsed;
        if (interpolated < TimeSpan.Zero)
        {
            interpolated = TimeSpan.Zero;
        }

        if (Duration > TimeSpan.Zero && interpolated > Duration)
        {
            interpolated = Duration;
        }

        return interpolated;
    }
}
