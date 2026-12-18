using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SpotifyDynamicIsland.Models;

public sealed class TrackInfo
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string SourceAppId { get; set; } = string.Empty;
    public bool IsPlaying { get; set; }
    public TimeSpan Position { get; set; }
    public TimeSpan Duration { get; set; }
    public DateTimeOffset TimelineUpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public BitmapImage? AlbumArt { get; set; }
    public Color AccentColor { get; set; } = Color.FromRgb(29, 185, 84);

    public string TrackKey => $"{Artist.Trim().ToLowerInvariant()}||{Title.Trim().ToLowerInvariant()}";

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
