using System;
using Xunit;
using SpotifyDynamicIsland.Models;
using SpotifyDynamicIsland.Services;

namespace SpotifyDynamicIsland.Tests;

public class LyricsParsingTests
{
    [Fact]
    public void ParseLrc_Null_ReturnsEmpty()
    {
        Assert.Empty(LyricsService.ParseLrc(null));
    }

    [Fact]
    public void ParseLrc_Empty_ReturnsEmpty()
    {
        Assert.Empty(LyricsService.ParseLrc(string.Empty));
    }

    [Fact]
    public void ParseLrc_WhitespaceOnly_ReturnsEmpty()
    {
        Assert.Empty(LyricsService.ParseLrc("   \n  \t  "));
    }

    [Fact]
    public void ParseLrc_SingleTimestampLine()
    {
        var lines = LyricsService.ParseLrc("[01:23.45] Hello world");
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(23) + TimeSpan.FromMilliseconds(450), lines[0].Timestamp);
        Assert.Equal("Hello world", lines[0].Text);
    }

    [Fact]
    public void ParseLrc_MinutesSecondsFormat()
    {
        var lines = LyricsService.ParseLrc("[01:23] text");
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(23), lines[0].Timestamp);
        Assert.Equal("text", lines[0].Text);
    }

    [Fact]
    public void ParseLrc_MultipleTimestampsPerLine()
    {
        var lines = LyricsService.ParseLrc("[00:12.00][01:15.50]Chorus");
        Assert.Equal(2, lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(12), lines[0].Timestamp);
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(15) + TimeSpan.FromMilliseconds(500), lines[1].Timestamp);
        Assert.Equal("Chorus", lines[0].Text);
        Assert.Equal("Chorus", lines[1].Text);
    }

    [Fact]
    public void ParseLrc_MetadataTagsAreSkipped()
    {
        var lrc = "[ar:Artist]\n[ti:Title]\n[offset:500]\n[00:10] real lyric\n[by:Someone]";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromSeconds(10), lines[0].Timestamp);
        Assert.Equal("real lyric", lines[0].Text);
    }

    [Fact]
    public void ParseLrc_PlainTextAndEmptyLinesAreSkipped()
    {
        var lrc = "just some text\n\n   \n[00:05] real";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromSeconds(5), lines[0].Timestamp);
        Assert.Equal("real", lines[0].Text);
    }

    [Fact]
    public void ParseLrc_SortsChronologicallyRegardlessOfInputOrder()
    {
        var lines = LyricsService.ParseLrc("[00:20] b\n[00:10] a\n[00:15] c");
        Assert.Equal(3, lines.Count);
        Assert.Equal("a", lines[0].Text);
        Assert.Equal("c", lines[1].Text);
        Assert.Equal("b", lines[2].Text);
    }

    [Fact]
    public void ParseLrc_ThreeDigitFraction()
    {
        var lines = LyricsService.ParseLrc("[00:01.234] x");
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(234), lines[0].Timestamp);
    }

    [Fact]
    public void ParseLrc_ColonFractionSeparator()
    {
        // [mm:ss:xx] means minutes:seconds.hundredths
        var lines = LyricsService.ParseLrc("[01:23:45] text");
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(23) + TimeSpan.FromMilliseconds(450), lines[0].Timestamp);
    }

    [Fact]
    public void ParseLrc_Utf8BomIsTolerated()
    {
        var lines = LyricsService.ParseLrc("\uFEFF[00:07] after bom");
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromSeconds(7), lines[0].Timestamp);
    }

    [Fact]
    public void ParseLrc_TimestampOnlyLineWithEmptyTextIsSkipped()
    {
        var lines = LyricsService.ParseLrc("[00:10]\n[00:20]   \n[00:30] ok");
        Assert.Single(lines);
        Assert.Equal(TimeSpan.FromSeconds(30), lines[0].Timestamp);
        Assert.Equal("ok", lines[0].Text);
    }

    [Fact]
    public void FindActiveLineIndex_EmptyOrNull_ReturnsMinusOne()
    {
        Assert.Equal(-1, LyricsService.FindActiveLineIndex(Array.Empty<LyricLine>(), TimeSpan.Zero));
        Assert.Equal(-1, LyricsService.FindActiveLineIndex(null!, TimeSpan.Zero));
    }

    [Fact]
    public void FindActiveLineIndex_BeforeFirstLine_ReturnsMinusOne()
    {
        var lines = new LyricLine[]
        {
            new(TimeSpan.FromSeconds(10), "a"),
            new(TimeSpan.FromSeconds(20), "b"),
        };
        Assert.Equal(-1, LyricsService.FindActiveLineIndex(lines, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void FindActiveLineIndex_ExactMatch_ReturnsThatIndex()
    {
        var lines = new LyricLine[]
        {
            new(TimeSpan.FromSeconds(10), "a"),
            new(TimeSpan.FromSeconds(20), "b"),
        };
        Assert.Equal(1, LyricsService.FindActiveLineIndex(lines, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void FindActiveLineIndex_BetweenLines_ReturnsLatestAtOrBefore()
    {
        var lines = new LyricLine[]
        {
            new(TimeSpan.FromSeconds(10), "a"),
            new(TimeSpan.FromSeconds(20), "b"),
            new(TimeSpan.FromSeconds(30), "c"),
        };
        Assert.Equal(1, LyricsService.FindActiveLineIndex(lines, TimeSpan.FromSeconds(25)));
    }

    [Fact]
    public void FindActiveLineIndex_AfterLastLine_ReturnsLastIndex()
    {
        var lines = new LyricLine[]
        {
            new(TimeSpan.FromSeconds(10), "a"),
            new(TimeSpan.FromSeconds(20), "b"),
        };
        Assert.Equal(1, LyricsService.FindActiveLineIndex(lines, TimeSpan.FromSeconds(999)));
    }

    [Fact]
    public void FindActiveLineIndex_OffsetMsPushesTargetForward()
    {
        var lines = new LyricLine[]
        {
            new(TimeSpan.FromSeconds(10), "a"),
            new(TimeSpan.FromSeconds(20), "b"),
        };
        // position 15s + 100ms offset -> target 15.1s -> still "a" (index 0)
        Assert.Equal(0, LyricsService.FindActiveLineIndex(lines, TimeSpan.FromSeconds(15), offsetMs: 100));
        // position 10s + 10s offset -> target 20s -> exact "b" (index 1)
        Assert.Equal(1, LyricsService.FindActiveLineIndex(lines, TimeSpan.FromSeconds(10), offsetMs: 10_000));
    }

    [Fact]
    public void ParseLrc_StripsSyncCreditLineAtStart()
    {
        var lrc = "[00:00] Synced by CoolUser123\n[00:05] First real line\n[00:10] Second line";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Equal(2, lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(5), lines[0].Timestamp);
        Assert.Equal("First real line", lines[0].Text);
        Assert.Equal(TimeSpan.FromSeconds(10), lines[1].Timestamp);
        Assert.Equal("Second line", lines[1].Text);
    }

    [Fact]
    public void ParseLrc_StripsSyncCreditLineInMiddleOfSong()
    {
        var lrc = "[00:00] Opening line\n[00:30] LRC by user_42\n[00:35] Middle line\n[00:40] Closing line";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Equal(3, lines.Count);
        Assert.Equal("Opening line", lines[0].Text);
        Assert.Equal("Middle line", lines[1].Text);
        Assert.Equal("Closing line", lines[2].Text);
    }

    [Fact]
    public void ParseLrc_StripsMultilingualSyncCreditsAnywhere()
    {
        var lrc = "[00:00] Real lyric one\n"
            + "[00:05] Senkronize eden kullanici\n"
            + "[00:10] Sincronizado por usuario\n"
            + "[00:15] Synchronisé par Utilisateur\n"
            + "[00:20] Synchronisiert von Nutzer\n"
            + "[00:25] Sincronizzato da Utente\n"
            + "[00:30] Синхронизировано\n"
            + "[00:35] Real lyric two";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Equal(2, lines.Count);
        Assert.Equal("Real lyric one", lines[0].Text);
        Assert.Equal("Real lyric two", lines[1].Text);
    }

    [Fact]
    public void ParseLrc_StripsSyncCreditWithNoHandle()
    {
        var lrc = "[00:00] Synced by\n[00:05] real line";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Single(lines);
        Assert.Equal("real line", lines[0].Text);
    }

    [Fact]
    public void ParseLrc_DoesNotStripFullSentenceContainingCreditWords()
    {
        var lrc = "[00:00] Synced by the rhythm of the night\n[00:05] real line";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Equal(2, lines.Count);
        Assert.Equal("Synced by the rhythm of the night", lines[0].Text);
        Assert.Equal("real line", lines[1].Text);
    }

    [Fact]
    public void ParseLrc_DoesNotStripLyricLineContainingCreditPhrase()
    {
        var lrc = "[00:00] This LRC by is just part of the song\n[00:05] real line";
        var lines = LyricsService.ParseLrc(lrc);
        Assert.Equal(2, lines.Count);
        Assert.Equal("This LRC by is just part of the song", lines[0].Text);
        Assert.Equal("real line", lines[1].Text);
    }

    [Fact]
    public void ParseLrc_AllCreditLines_AreAllStripped()
    {
        var lrc = "[00:00] Synced by user\n[00:05] LRC by someone";
        Assert.Empty(LyricsService.ParseLrc(lrc));
    }
}
