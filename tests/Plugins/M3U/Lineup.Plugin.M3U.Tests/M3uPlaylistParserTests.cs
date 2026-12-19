using System.Text;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies extended M3U parsing, limits, URL validation and player options.</summary>
public sealed class M3uPlaylistParserTests
{
    /// <summary>Verifies standard attributes, comma-bearing titles, groups, CRLF, BOM and the header guide URL are read.</summary>
    [Fact]
    public void Parse_ExtendedPlaylist_ReadsEntryMetadata()
    {
        // Arrange
        var content = "\uFEFF#EXTM3U x-tvg-url=\"not a url, https://guide.test/xmltv.xml\"\r\n" +
            "#EXTINF:-1 tvg-id=\"news.us\" tvg-name=\"News HD\" tvg-logo=\"https://logo.test/n.png\" tvg-chno=\"5.1\" group-title=\"News, Local\",News, Weather & Sports\r\n" +
            "http://stream.test/news.ts\r\n" +
            "#EXTGRP:Movies\r\n" +
            "#EXTINF:0 channel-number=7,Movies\r\n" +
            "udp://239.0.0.1:1234\r\n";

        // Act
        var playlist = M3uPlaylistParser.Parse(content);

        // Assert
        Assert.Equal(new Uri("https://guide.test/xmltv.xml"), playlist.GuideUrl);
        Assert.Equal(0, playlist.SkippedEntries);
        Assert.Collection(
            playlist.Entries,
            news =>
            {
                Assert.Equal("News, Weather & Sports", news.Name);
                Assert.Equal("news.us", news.TvgId);
                Assert.Equal("News HD", news.TvgName);
                Assert.Equal("https://logo.test/n.png", news.Logo);
                Assert.Equal("5.1", news.ChannelNumber);
                Assert.Equal("News, Local", news.Group);
                Assert.Equal(new Uri("http://stream.test/news.ts"), news.StreamUrl);
            },
            movies =>
            {
                Assert.Equal("Movies", movies.Name);
                Assert.Equal("7", movies.ChannelNumber);
                Assert.Equal("Movies", movies.Group);
                Assert.Null(movies.TvgId);
                Assert.Equal("udp", movies.StreamUrl.Scheme);
            });
    }

    /// <summary>Verifies unsupported, malformed and unresolved stream locations are skipped and relative locations use the playlist URL.</summary>
    [Fact]
    public void Parse_InvalidOrUnsupportedUrls_SkipsEntries()
    {
        // Arrange
        var content = "#EXTM3U\n#EXTINF:-1,Local file\nfile:///etc/passwd\n#EXTINF:-1,Script\njavascript:alert(1)\n" +
            "#EXTINF:-1,Relative\nlive/one.m3u8\n#EXTINF:-1,Fragment\nhttps://stream.test/two.ts#frag\n";

        // Act
        var withoutBase = M3uPlaylistParser.Parse(content);
        var withBase = M3uPlaylistParser.Parse(content, new Uri("https://provider.test/lists/playlist.m3u"));

        // Assert
        Assert.Equal(3, withoutBase.SkippedEntries);
        Assert.Equal("Fragment", Assert.Single(withoutBase.Entries).Name);
        Assert.Equal(2, withBase.SkippedEntries);
        Assert.Equal(new Uri("https://provider.test/lists/live/one.m3u8"), withBase.Entries[0].StreamUrl);
        Assert.Equal("https://stream.test/two.ts", withBase.Entries[1].StreamUrl.AbsoluteUri);
    }

    /// <summary>Verifies root-relative and scheme-relative locations resolve against the playlist URL instead of becoming file URLs.</summary>
    [Fact]
    public void Parse_RootAndSchemeRelativeUrls_ResolveAgainstPlaylistUrl()
    {
        // Arrange
        var content = "#EXTM3U\n#EXTINF:-1,Root\n/live/one.ts\n#EXTINF:-1,Scheme\n//cdn.test/two.ts\n#EXTINF:-1,Unc\n\\\\server\\share\\three.ts\n";

        // Act
        var withoutBase = M3uPlaylistParser.Parse(content);
        var withBase = M3uPlaylistParser.Parse(content, new Uri("https://provider.test/lists/playlist.m3u"));

        // Assert
        Assert.Empty(withoutBase.Entries);
        Assert.Equal(3, withoutBase.SkippedEntries);
        Assert.Equal(1, withBase.SkippedEntries);
        Assert.Collection(
            withBase.Entries,
            root => Assert.Equal(new Uri("https://provider.test/live/one.ts"), root.StreamUrl),
            scheme => Assert.Equal(new Uri("https://cdn.test/two.ts"), scheme.StreamUrl));
    }

    /// <summary>Verifies non-playlist responses such as HTML error pages are rejected rather than producing an empty lineup.</summary>
    [Theory]
    [InlineData("<html><body>Forbidden</body></html>")]
    [InlineData("")]
    [InlineData("http://stream.test/a.ts")]
    public void Parse_MissingHeader_Throws(string content)
    {
        // Arrange
        var parse = () => M3uPlaylistParser.Parse(content);

        // Act
        var exception = Record.Exception(parse);

        // Assert
        Assert.Contains("#EXTM3U", Assert.IsType<InvalidDataException>(exception).Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies line and entry limits fail explicitly.</summary>
    [Fact]
    public void Parse_ExceedsLimits_Throws()
    {
        // Arrange
        var longLine = "#EXTM3U\n#EXTINF:-1," + new string('x', M3uPlaylistParser.MaximumLineLength) + "\nhttp://stream.test/a.ts\n";
        var entries = new StringBuilder("#EXTM3U\n");
        for (var index = 0; index <= M3uPlaylistParser.MaximumEntries; index++)
        {
            entries.Append("http://stream.test/").Append(index).Append('\n');
        }

        // Act
        var lineError = Record.Exception(() => M3uPlaylistParser.Parse(longLine));
        var entryError = Record.Exception(() => M3uPlaylistParser.Parse(entries.ToString()));

        // Assert
        Assert.Contains("line", Assert.IsType<InvalidDataException>(lineError).Message, StringComparison.Ordinal);
        Assert.Contains("entry", Assert.IsType<InvalidDataException>(entryError).Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies VLC options and Kodi pipe headers become normalized per-entry options and do not leak into the stream URL.</summary>
    [Fact]
    public void Parse_PlayerOptions_NormalizesHttpIdentity()
    {
        // Arrange
        var content = "#EXTM3U\n#EXTVLCOPT:http-user-agent=VlcAgent/1.0\n#EXTINF:-1,One\nhttp://stream.test/one.ts\n" +
            "#EXTINF:-1,Two\nhttp://stream.test/two.ts|User-Agent=Kodi%2F20&Referer=https://site.test/&X-Token=abc\n";

        // Act
        var playlist = M3uPlaylistParser.Parse(content);

        // Assert
        Assert.Equal("VlcAgent/1.0", playlist.Entries[0].Options["http-user-agent"]);
        var two = playlist.Entries[1];
        Assert.Equal(new Uri("http://stream.test/two.ts"), two.StreamUrl);
        Assert.Equal("Kodi/20", two.Options["http-user-agent"]);
        Assert.Equal("https://site.test/", two.Options["http-referrer"]);
        Assert.Equal("abc", two.Options["http-header:X-Token"]);
        Assert.False(playlist.Entries[0].Options.ContainsKey("http-referrer"));
    }

    /// <summary>Verifies the stream reader removes a UTF-8 byte-order mark and enforces the byte limit.</summary>
    [Fact]
    public async Task ParseAsync_ReadsUtf8AndEnforcesByteLimit()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("#EXTM3U\n#EXTINF:-1,Caf\u00e9\nhttp://stream.test/a.ts\n")).ToArray();
        await using var content = new MemoryStream(bytes);
        await using var oversized = new MemoryStream(new byte[M3uPlaylistParser.MaximumBytes + 1]);

        // Act
        var playlist = await M3uPlaylistParser.ParseAsync(content, null, TestContext.Current.CancellationToken);
        var exception = await Record.ExceptionAsync(() => M3uPlaylistParser.ParseAsync(oversized, null, TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("Caf\u00e9", Assert.Single(playlist.Entries).Name);
        Assert.Contains("MiB", Assert.IsType<InvalidDataException>(exception).Message, StringComparison.Ordinal);
    }
}
