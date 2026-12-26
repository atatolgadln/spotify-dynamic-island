using System;
using Xunit;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Tests;

public class LyricsNormalizationTests
{
    [Fact]
    public void Normalize_NullOrWhitespace_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, LyricsService.Normalize(null));
        Assert.Equal(string.Empty, LyricsService.Normalize(""));
        Assert.Equal(string.Empty, LyricsService.Normalize("   \t"));
    }

    [Fact]
    public void Normalize_CollapsesInternalWhitespaceAndTrims()
    {
        Assert.Equal("a b c", LyricsService.Normalize("  a   \t b \n c  "));
    }

    [Fact]
    public void StripTitleNoise_RemasteredSuffixes()
    {
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song - Remastered 2011"));
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song - 2015 Remaster"));
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song [Remastered]"));
    }

    [Fact]
    public void StripTitleNoise_FeaturedAndEditions()
    {
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song (feat. Artist)"));
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song (ft. Artist)"));
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song - Radio Edit"));
        Assert.Equal("Song", LyricsService.StripTitleNoise("Song - Live"));
    }

    [Fact]
    public void StripTitleNoise_UntouchedAndEmpty()
    {
        Assert.Equal("My Song", LyricsService.StripTitleNoise("My Song"));
        Assert.Equal(string.Empty, LyricsService.StripTitleNoise(""));
        Assert.Equal(string.Empty, LyricsService.StripTitleNoise(null!));
    }

    [Fact]
    public void StripArtistNoise_FeaturedAndJoins()
    {
        Assert.Equal("Artist", LyricsService.StripArtistNoise("Artist feat. Someone"));
        Assert.Equal("Artist", LyricsService.StripArtistNoise("Artist ft. Someone"));
        Assert.Equal("Artist", LyricsService.StripArtistNoise("Artist & Someone"));
        Assert.Equal("Artist", LyricsService.StripArtistNoise("Artist, Someone"));
    }

    [Fact]
    public void StripArtistNoise_UntouchedAndEmpty()
    {
        Assert.Equal("The Artist", LyricsService.StripArtistNoise("The Artist"));
        Assert.Equal(string.Empty, LyricsService.StripArtistNoise(""));
        Assert.Equal(string.Empty, LyricsService.StripArtistNoise(null!));
    }

    [Fact]
    public void TryParseTimestamp_ValidForms()
    {
        Assert.True(LyricsService.TryParseTimestamp("01:23.45", out var t));
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(23) + TimeSpan.FromMilliseconds(450), t);

        Assert.True(LyricsService.TryParseTimestamp("01:23", out t));
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(23), t);

        Assert.True(LyricsService.TryParseTimestamp("00:01.5", out t));
        Assert.Equal(TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(500), t);

        Assert.True(LyricsService.TryParseTimestamp("01:23:45", out t));
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(23) + TimeSpan.FromMilliseconds(450), t);
    }

    [Fact]
    public void TryParseTimestamp_RejectsMetadataAndMalformed()
    {
        Assert.False(LyricsService.TryParseTimestamp("ar:Artist", out _));
        Assert.False(LyricsService.TryParseTimestamp("offset:500", out _));
        Assert.False(LyricsService.TryParseTimestamp(string.Empty, out _));
        Assert.False(LyricsService.TryParseTimestamp(":45", out _));
        Assert.False(LyricsService.TryParseTimestamp("01:", out _));
        Assert.False(LyricsService.TryParseTimestamp("01:ab", out _));
        Assert.False(LyricsService.TryParseTimestamp("01:23.4567", out _)); // fraction longer than 3 digits
    }
}
