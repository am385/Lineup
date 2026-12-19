using System.Text.Json;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies M3U adapter validation, secret-preserving settings and connection probes.</summary>
public sealed class M3uPhysicalTunerDriverTests
{
    /// <summary>Verifies unsafe or out-of-range settings are rejected without network access.</summary>
    [Theory]
    [InlineData("ftp://provider.test/list.m3u", 2, "playlist", 1)]
    [InlineData("http://user:pass@provider.test/list.m3u", 2, "playlist", 1)]
    [InlineData("http://provider.test/list.m3u#part", 2, "playlist", 1)]
    [InlineData("http://provider.test/list.m3u", 0, "playlist", 1)]
    [InlineData("http://provider.test/list.m3u", 2, "random", 1)]
    [InlineData("http://provider.test/list.m3u", 2, "playlist", 0)]
    public void Validate_InvalidSettings_ReturnsError(string url, int maximumStreams, string numbering, int startingChannel)
    {
        // Arrange
        var driver = new M3uPhysicalTunerDriver(new RejectingProcessFactory());
        var configuration = Adapter(new M3uPhysicalConfiguration
        {
            PlaylistUrl = url,
            MaximumStreams = maximumStreams,
            ChannelNumbering = numbering,
            StartingChannelNumber = startingChannel
        });

        // Act
        var errors = driver.Validate(configuration);

        // Assert
        Assert.Single(errors);
    }

    /// <summary>Verifies the credential-bearing playlist URL is never returned and is preserved across unrelated edits.</summary>
    [Fact]
    public void Settings_PlaylistUrl_IsSecretAndPreserved()
    {
        // Arrange
        var driver = new M3uPhysicalTunerDriver(new RejectingProcessFactory());
        var configuration = Adapter(new M3uPhysicalConfiguration { PlaylistUrl = "https://provider.test/get.php?password=secret" });

        // Act
        var settings = driver.GetSettings(configuration);
        var applied = driver.ApplySettings(configuration,
        [
            new AdapterSettingEdit { Key = "playlistUrl", Action = AdapterSettingEditAction.Preserve },
            new AdapterSettingEdit { Key = "maximumStreams", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(4) },
            new AdapterSettingEdit { Key = "channelNumbering", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement("sequential") }
        ]);
        var rejected = driver.ApplySettings(configuration, [new AdapterSettingEdit { Key = "playlistUrl", Action = AdapterSettingEditAction.Clear }]);

        // Assert
        var url = Assert.Single(settings.Values, value => value.Key == "playlistUrl");
        Assert.Null(url.Value);
        Assert.True(url.HasValue);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(settings), StringComparison.Ordinal);
        var updated = M3uPhysicalConfiguration.Read(applied.Configuration!.Configuration);
        Assert.Equal("https://provider.test/get.php?password=secret", updated.PlaylistUrl);
        Assert.Equal(4, updated.MaximumStreams);
        Assert.Equal(M3uPhysicalConfiguration.SequentialNumbering, updated.ChannelNumbering);
        Assert.Null(rejected.Configuration);
        Assert.Contains("playlistUrl", rejected.Errors.Keys);
    }

    /// <summary>Verifies the probe downloads the playlist and reports safe counts without credentials.</summary>
    [Fact]
    public async Task Probe_Playlist_ReportsSafeSummary()
    {
        // Arrange
        const string url = "https://provider.test/get.php?password=secret";
        var handler = new StubHttpHandler().OnText(url, "#EXTM3U x-tvg-url=\"https://guide.test/epg.xml\"\n#EXTINF:-1,A\nhttp://s.test/a\n#EXTINF:-1,B\nfile:///etc/passwd\n");
        var driver = new M3uPhysicalTunerDriver(new NetworkStreamAcquisition(new RejectingProcessFactory()), configuration => new M3uHttpClient(configuration, handler));

        // Act
        var result = await driver.ProbeAsync(Adapter(new M3uPhysicalConfiguration { PlaylistUrl = url }), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("provider.test", result.SuggestedName);
        Assert.Equal(["provider.test", "1", "1", "Yes"], result.Details.Select(detail => detail.Value));
        Assert.DoesNotContain(result.Details, detail => detail.Value.Contains("secret", StringComparison.Ordinal));
    }

    private static AdapterConfiguration Adapter(M3uPhysicalConfiguration configuration) =>
        new(M3uPhysicalTunerDriver.DriverKind, JsonSerializer.SerializeToElement(configuration));
}
