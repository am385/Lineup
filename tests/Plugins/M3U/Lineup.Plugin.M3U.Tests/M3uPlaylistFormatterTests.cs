using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies provider-neutral M3U output formatting.</summary>
public sealed class M3uPlaylistFormatterTests
{
    /// <summary>Verifies header guide attributes, optional entry attributes and escaping of quotes and line breaks.</summary>
    [Fact]
    public void Format_EscapesAttributesAndOmitsEmptyValues()
    {
        // Arrange
        var playlist = new M3uPlaylist
        {
            GuideUrl = new Uri("http://lineup.test/api/xmltv"),
            Entries =
            [
                new M3uEntry
                {
                    Name = "News\r\nInjected",
                    StreamUrl = new Uri("http://lineup.test/m3u/1/stream/5.1"),
                    TvgId = "news\"id",
                    ChannelNumber = "5.1",
                    Logo = "",
                    Group = "Local"
                }
            ]
        };

        // Act
        var text = M3uPlaylistFormatter.Format(playlist);

        // Assert
        Assert.Equal(
            "#EXTM3U url-tvg=\"http://lineup.test/api/xmltv\" x-tvg-url=\"http://lineup.test/api/xmltv\"\n" +
            "#EXTINF:-1 tvg-id=\"news'id\" tvg-chno=\"5.1\" group-title=\"Local\",News Injected\n" +
            "http://lineup.test/m3u/1/stream/5.1\n",
            text);
    }

    /// <summary>Verifies formatted output parses back to equivalent entries.</summary>
    [Fact]
    public void Format_ParseRoundTrip_PreservesEntries()
    {
        // Arrange
        var entry = new M3uEntry
        {
            Name = "Sports, Live",
            StreamUrl = new Uri("http://lineup.test/stream/7"),
            TvgId = "sports.us",
            TvgName = "Sports",
            Logo = "http://logo.test/s.png",
            ChannelNumber = "7",
            Group = "Sports"
        };

        // Act
        var parsed = M3uPlaylistParser.Parse(M3uPlaylistFormatter.Format(new M3uPlaylist { Entries = [entry] }));

        // Assert
        var actual = Assert.Single(parsed.Entries);
        Assert.Equal(entry.Name, actual.Name);
        Assert.Equal(entry.StreamUrl, actual.StreamUrl);
        Assert.Equal(entry.TvgId, actual.TvgId);
        Assert.Equal(entry.TvgName, actual.TvgName);
        Assert.Equal(entry.Logo, actual.Logo);
        Assert.Equal(entry.ChannelNumber, actual.ChannelNumber);
        Assert.Equal(entry.Group, actual.Group);
        Assert.Null(parsed.GuideUrl);
    }
}
