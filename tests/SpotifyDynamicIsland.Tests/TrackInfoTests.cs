using Xunit;
using SpotifyDynamicIsland.Models;

namespace SpotifyDynamicIsland.Tests;

public class TrackInfoTests
{
    [Fact]
    public void TrackKey_FormatsAppArtistTitleLowercaseTrimmed()
    {
        var track = new TrackInfo
        {
            SourceAppId = "  Spotify.exe  ",
            Artist = "  The Artist  ",
            Title = "  The Title  ",
        };
        Assert.Equal("spotify.exe||the artist||the title", track.TrackKey);
    }

    [Fact]
    public void GetInterpolatedPosition_NotPlaying_ReturnsPositionUnchanged()
    {
        var track = new TrackInfo { IsPlaying = false, Position = TimeSpan.FromSeconds(42) };
        Assert.Equal(TimeSpan.FromSeconds(42), track.GetInterpolatedPosition());
    }

    [Fact]
    public void GetInterpolatedPosition_PlayingNow_ApproximatelyPosition()
    {
        var track = new TrackInfo
        {
            IsPlaying = true,
            Position = TimeSpan.FromSeconds(10),
            TimelineUpdatedAt = DateTimeOffset.UtcNow,
        };
        var result = track.GetInterpolatedPosition();
        Assert.InRange(result, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10).Add(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void GetInterpolatedPosition_Playing_ClampedAtDuration()
    {
        var track = new TrackInfo
        {
            IsPlaying = true,
            Position = TimeSpan.FromSeconds(250),
            Duration = TimeSpan.FromSeconds(300),
            TimelineUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        Assert.Equal(TimeSpan.FromSeconds(300), track.GetInterpolatedPosition());
    }
}
