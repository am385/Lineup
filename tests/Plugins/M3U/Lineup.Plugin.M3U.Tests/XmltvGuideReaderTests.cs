using System.Text;
using Lineup.Core.Common.Guides;
using Lineup.Core.Extensibility.Guides;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies the portable XMLTV reader's mapping, filtering, timestamp handling and hardening.</summary>
public sealed class XmltvGuideReaderTests
{
    /// <summary>Verifies channels and programmes map to provider-neutral guide models keyed by XMLTV channel identifier.</summary>
    [Fact]
    public async Task Read_Document_MapsChannelsAndProgrammes()
    {
        // Arrange
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <tv generator-info-name="test" source-info-name="Provider">
              <channel id="news.us">
                <display-name>101 News</display-name>
                <display-name>News</display-name>
                <lcn>101</lcn>
                <icon src="https://img.test/news.png" />
              </channel>
              <channel id="sports.us"><display-name>205</display-name><display-name>Sports</display-name></channel>
              <channel id="movies.us"><display-name>Movies</display-name></channel>
              <programme start="20261218100000 +0200" stop="20261218110000+0200" channel="news.us">
                <title lang="en">Morning</title>
                <sub-title>Pilot</sub-title>
                <desc>Headlines.</desc>
                <category>News</category><category>news</category>
                <episode-num system="xmltv_ns">1.4.0/1</episode-num>
                <credits><presenter>Anchor</presenter></credits>
                <new />
              </programme>
              <programme start="202612181100" stop="202612181200" channel="news.us">
                <title>Noon</title>
                <episode-num system="xmltv_ns">1.4.0/1</episode-num>
                <episode-num system="onscreen">Part 2</episode-num>
                <previously-shown />
              </programme>
            </tv>
            """;
        var sourceId = GuideSourceId.New();

        // Act
        var import = await XmltvGuideReader.ReadAsync(Utf8(xml), sourceId, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["news.us", "sports.us", "movies.us"], import.Channels.Select(channel => channel.Id.ProviderKey));
        Assert.All(import.Channels, channel => Assert.Equal(sourceId, channel.Id.GuideSourceId));
        Assert.Equal(["101", "205", "movies.us"], import.Channels.Select(channel => channel.Number));
        Assert.Equal(["News", "Sports", "Movies"], import.Channels.Select(channel => channel.Name));
        Assert.Equal("https://img.test/news.png", import.Channels[0].ImageUrl);
        var morning = import.Programs[0];
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero), morning.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), morning.EndUtc);
        Assert.Equal(("Morning", "Pilot", "Headlines.", "S02E05", true), (morning.Title, morning.EpisodeTitle, morning.Synopsis, morning.EpisodeNumber, morning.IsFirstAiring));
        Assert.Equal(["News"], morning.Categories);
        Assert.Equal("Anchor", Assert.Single(morning.Metadata!.Credits).Name);
        Assert.Equal("en", morning.Metadata.PrimaryTitleLanguage);
        var noon = import.Programs[1];
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero), noon.StartUtc);
        Assert.Equal(("Part 2", false), (noon.EpisodeNumber, noon.IsFirstAiring));
        Assert.Equal((morning.StartUtc, noon.EndUtc), (import.CoverageStartUtc, import.CoverageEndUtc));
        Assert.Contains("source-info-name", import.SupplementalXml, StringComparison.Ordinal);
        Assert.DoesNotContain("generator-info-name", import.SupplementalXml, StringComparison.Ordinal);
    }

    /// <summary>Verifies the channel filter excludes channels, their programmes, and programmes for undeclared channels.</summary>
    [Fact]
    public async Task Read_ChannelFilter_ExcludesUnselectedAndOrphanProgrammes()
    {
        // Arrange
        const string xml = """
            <tv>
              <channel id="a"><display-name>A</display-name></channel>
              <channel id="b"><display-name>B</display-name></channel>
              <programme start="20260101000000" stop="20260101010000" channel="a"><title>A1</title></programme>
              <programme start="20260101000000" stop="20260101010000" channel="b"><title>B1</title></programme>
              <programme start="20260101000000" stop="20260101010000" channel="c"><title>C1</title></programme>
              <programme start="20260101010000" stop="20260101000000" channel="a"><title>Backwards</title></programme>
              <programme start="20260101020000" stop="20260101030000" channel="a"><title> </title></programme>
            </tv>
            """;
        var options = new XmltvGuideReadOptions { IncludeChannel = id => id is "a" or "c" };

        // Act
        var import = await XmltvGuideReader.ReadAsync(Utf8(xml), GuideSourceId.New(), options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("a", Assert.Single(import.Channels).Id.ProviderKey);
        Assert.Equal("A1", Assert.Single(import.Programs).Title);
    }

    /// <summary>Verifies documents with DTDs, non-XMLTV roots and excessive programmes are rejected.</summary>
    [Theory]
    [InlineData("<!DOCTYPE tv [<!ENTITY x \"y\">]><tv>&x;</tv>")]
    [InlineData("<rss />")]
    [InlineData(TwoProgrammeDocument)]
    [InlineData("<tv><channel>")]
    public async Task Read_InvalidDocument_ThrowsInvalidData(string xml)
    {
        // Arrange
        var options = new XmltvGuideReadOptions { MaximumPrograms = 1 };

        // Act
        var exception = await Record.ExceptionAsync(() => XmltvGuideReader.ReadAsync(Utf8(xml), GuideSourceId.New(), options, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(exception);
    }

    private const string TwoProgrammeDocument =
        "<tv><channel id=\"a\" />" +
        "<programme start=\"20260101000000\" stop=\"20260101010000\" channel=\"a\"><title>1</title></programme>" +
        "<programme start=\"20260101010000\" stop=\"20260101020000\" channel=\"a\"><title>2</title></programme></tv>";

    private static MemoryStream Utf8(string xml) => new(Encoding.UTF8.GetBytes(xml));
}
