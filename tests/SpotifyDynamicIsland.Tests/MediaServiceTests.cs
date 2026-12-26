using Xunit;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Tests;

public class MediaServiceTests
{
    [Fact]
    public void IsSpotifyAppId_NullOrWhitespace_ReturnsFalse()
    {
        Assert.False(MediaService.IsSpotifyAppId(null));
        Assert.False(MediaService.IsSpotifyAppId(""));
        Assert.False(MediaService.IsSpotifyAppId("   "));
    }

    [Fact]
    public void IsSpotifyAppId_SpotifyReturnsTrue()
    {
        Assert.True(MediaService.IsSpotifyAppId("Spotify.exe"));
        Assert.True(MediaService.IsSpotifyAppId("spotify.exe"));
        Assert.True(MediaService.IsSpotifyAppId("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"));
    }

    [Fact]
    public void IsSpotifyAppId_OtherAppsReturnFalse()
    {
        Assert.False(MediaService.IsSpotifyAppId("Chrome"));
        Assert.False(MediaService.IsSpotifyAppId("msedge"));
        Assert.False(MediaService.IsSpotifyAppId("VLC"));
    }

    [Fact]
    public void GetFriendlyAppName_NullReturnsMedia()
    {
        Assert.Equal("Media", MediaService.GetFriendlyAppName(null));
    }

    [Fact]
    public void GetFriendlyAppName_KnownApps()
    {
        Assert.Equal("Spotify", MediaService.GetFriendlyAppName("Spotify.exe"));
        Assert.Equal("Chrome", MediaService.GetFriendlyAppName("chrome"));
        Assert.Equal("Edge", MediaService.GetFriendlyAppName("msedge"));
        Assert.Equal("Firefox", MediaService.GetFriendlyAppName("firefox"));
        Assert.Equal("VLC", MediaService.GetFriendlyAppName("vlc"));
    }

    [Fact]
    public void GetFriendlyAppName_FilePathAndEmpty()
    {
        Assert.Equal("Foo", MediaService.GetFriendlyAppName(@"C:\Apps\Foo.exe"));
        Assert.Equal("Media", MediaService.GetFriendlyAppName(""));
    }
}
