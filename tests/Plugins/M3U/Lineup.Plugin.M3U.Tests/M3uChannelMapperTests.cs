using Lineup.Core.Common.Streaming;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies playlist entries receive stable provider keys and deterministic channel numbers.</summary>
public sealed class M3uChannelMapperTests
{
    /// <summary>Verifies the first tvg-id is used as the key, while duplicates and missing identifiers get URL-independent generated keys.</summary>
    [Fact]
    public void Map_Keys_UseFirstTvgIdAndStableGeneratedFallbacks()
    {
        // Arrange
        var device = PhysicalDeviceId.New();
        var first = Playlist(Entry("News", "news.us", "http://a.test/1?token=one"), Entry("News HD", "news.us", "http://a.test/2?token=one"), Entry("Local", null, "http://a.test/3?token=one"));
        var rotated = Playlist(Entry("News", "news.us", "http://a.test/1?token=two"), Entry("News HD", "news.us", "http://a.test/2?token=two"), Entry("Local", null, "http://a.test/3?token=two"));

        // Act
        var mapped = M3uChannelMapper.Map(device, first, new M3uPhysicalConfiguration());
        var remapped = M3uChannelMapper.Map(device, rotated, new M3uPhysicalConfiguration());

        // Assert
        var keys = mapped.Select(channel => channel.Channel.Id.ProviderKey).ToArray();
        Assert.Equal("news.us", keys[0]);
        Assert.StartsWith(M3uChannelMapper.GeneratedKeyPrefix, keys[1], StringComparison.Ordinal);
        Assert.StartsWith(M3uChannelMapper.GeneratedKeyPrefix, keys[2], StringComparison.Ordinal);
        Assert.Equal(3, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(keys, remapped.Select(channel => channel.Channel.Id.ProviderKey));
        Assert.All(mapped, channel => Assert.DoesNotContain(channel.Channel.Metadata.Values, value => value.Contains("token", StringComparison.Ordinal)));
        Assert.Equal("news.us", mapped[1].Channel.Metadata["tvgId"]);
    }

    /// <summary>Verifies playlist numbers are kept once and gaps are filled sequentially without reusing playlist numbers.</summary>
    [Fact]
    public void Map_PlaylistNumbering_FillsMissingAndDuplicateNumbers()
    {
        // Arrange
        var playlist = Playlist(Entry("A", null, "http://a.test/a", "2"), Entry("B", null, "http://a.test/b"), Entry("C", null, "http://a.test/c", "2"), Entry("D", null, "http://a.test/d", "5.1"));

        // Act
        var mapped = M3uChannelMapper.Map(PhysicalDeviceId.New(), playlist, new M3uPhysicalConfiguration { StartingChannelNumber = 1 });

        // Assert
        Assert.Equal(["2", "1", "3", "5.1"], mapped.Select(channel => channel.Channel.ProviderNumber));
    }

    /// <summary>Verifies sequential numbering ignores playlist numbers and starts at the configured number.</summary>
    [Fact]
    public void Map_SequentialNumbering_IgnoresPlaylistNumbers()
    {
        // Arrange
        var playlist = Playlist(Entry("A", null, "http://a.test/a", "9"), Entry("B", null, "http://a.test/b", "8"));
        var configuration = new M3uPhysicalConfiguration { ChannelNumbering = M3uPhysicalConfiguration.SequentialNumbering, StartingChannelNumber = 100 };

        // Act
        var mapped = M3uChannelMapper.Map(PhysicalDeviceId.New(), playlist, configuration);

        // Assert
        Assert.Equal(["100", "101"], mapped.Select(channel => channel.Channel.ProviderNumber));
    }

    private static M3uPlaylist Playlist(params M3uEntry[] entries) => new() { Entries = entries };

    private static M3uEntry Entry(string name, string? tvgId, string url, string? number = null) =>
        new() { Name = name, TvgId = tvgId, StreamUrl = new Uri(url), ChannelNumber = number };
}
