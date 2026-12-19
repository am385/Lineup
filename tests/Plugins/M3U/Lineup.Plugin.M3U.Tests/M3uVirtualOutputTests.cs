using System.Text.Json;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies the standalone M3U output's shared playlist builder and adapter settings.</summary>
public sealed class M3uVirtualOutputTests
{
    /// <summary>Verifies channels are ordered, deduplicated and linked to escaped stream paths with Lineup XMLTV identifiers and only credential-free logos.</summary>
    [Fact]
    public void Build_Lineup_FormatsOrderedEntriesWithStreamLinksAndGuideIdentity()
    {
        // Arrange
        var channels = new[]
        {
            new ResolvedVirtualChannel("10", "Ten", [])
            {
                Metadata = new Dictionary<string, string> { ["logo"] = "https://panel.test/logo.php?username=user&password=secret" }
            },
            new ResolvedVirtualChannel("2.1", "News", [])
            {
                Metadata = new Dictionary<string, string> { ["logo"] = "https://img.test/news.png", ["group"] = "Local" }
            },
            new ResolvedVirtualChannel("2.1", "Duplicate", []),
            new ResolvedVirtualChannel("A B", "Spaced", [])
            {
                Metadata = new Dictionary<string, string> { ["logo"] = "file:///etc/passwd" }
            }
        };

        // Act
        var playlist = M3uOutputPlaylistBuilder.Build(channels, new Uri("http://lineup.test:8600/"), new Uri("http://lineup.test/api/xmltv"));

        // Assert
        Assert.Equal(
            "#EXTM3U url-tvg=\"http://lineup.test/api/xmltv\" x-tvg-url=\"http://lineup.test/api/xmltv\"\n" +
            "#EXTINF:-1 tvg-id=\"lineup.channel.2.1\" tvg-chno=\"2.1\" tvg-name=\"News\" tvg-logo=\"https://img.test/news.png\" group-title=\"Local\",News\n" +
            "http://lineup.test:8600/stream/2.1\n" +
            "#EXTINF:-1 tvg-id=\"lineup.channel.10\" tvg-chno=\"10\" tvg-name=\"Ten\",Ten\n" +
            "http://lineup.test:8600/stream/10\n" +
            "#EXTINF:-1 tvg-id=\"lineup.channel.A%20B\" tvg-chno=\"A B\" tvg-name=\"Spaced\",Spaced\n" +
            "http://lineup.test:8600/stream/A%20B\n",
            playlist);
        Assert.Equal(3, M3uPlaylistParser.Parse(playlist, new Uri("http://lineup.test/")).Entries.Count);
    }

    /// <summary>Verifies URL settings are validated, normalized to roots and editable through portable settings.</summary>
    [Fact]
    public void Settings_Urls_AreValidatedNormalizedAndEditable()
    {
        // Arrange
        var driver = new M3uVirtualTunerDriver();
        var configuration = driver.CreateDefaultConfiguration(VirtualDeviceId.New());
        var edit = (string key, string value) => new AdapterSettingEdit { Key = key, Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(value) };

        // Act
        var applied = driver.ApplySettings(configuration, [edit("advertisedBaseUrl", " https://tv.example/lineup "), edit("guideUrl", "https://tv.example/api/xmltv")]);
        var cleared = driver.ApplySettings(applied.Configuration!, [new AdapterSettingEdit { Key = "guideUrl", Action = AdapterSettingEditAction.Clear }]);
        var invalidBase = driver.ApplySettings(configuration, [edit("advertisedBaseUrl", "https://tv.example/?token=1")]);
        var invalidGuide = driver.ApplySettings(configuration, [edit("guideUrl", "https://user:secret@tv.example/guide.xml")]);
        var unknown = driver.ApplySettings(configuration, [edit("other", "value")]);

        // Assert
        Assert.Empty(driver.Validate(configuration));
        var typed = M3uOutputConfiguration.Read(applied.Configuration!.Configuration);
        Assert.Equal(new Uri("https://tv.example/lineup/"), typed.GetAdvertisedBaseUri());
        Assert.Equal(new Uri("https://tv.example/api/xmltv"), typed.GetGuideUri());
        Assert.True(Assert.Single(driver.GetSettings(applied.Configuration).Values, value => value.Key == "guideUrl").HasValue);
        Assert.Null(M3uOutputConfiguration.Read(cleared.Configuration!.Configuration).GuideUrl);
        Assert.Null(invalidBase.Configuration);
        Assert.Null(invalidGuide.Configuration);
        Assert.Contains("other", unknown.Errors.Keys);
        Assert.Single(driver.Validate(new AdapterConfiguration("hdhomerun", configuration.Configuration)));
    }
}
