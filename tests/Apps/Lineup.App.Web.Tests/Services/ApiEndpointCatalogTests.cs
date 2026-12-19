using System.Text.Json;
using Lineup.App.Web.Services;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Plugin.GuideOutputs.Xmltv.Plugin;
using Lineup.Plugin.LineupLink.Protocol;
using Lineup.Plugin.M3U;
using Lineup.Plugin.SiliconDust.HDHomeRun.VirtualTuner;
using Lineup.Plugin.WebPlayer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies the standardized API endpoints shown for each output follow its hosting mode and the routes that serve it.</summary>
public sealed class ApiEndpointCatalogTests : IDisposable
{
    private static readonly Uri ManagementBase = new("http://lineup.local:8080/app/");
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddLocalization(options => options.ResourcesPath = "Resources")
        .BuildServiceProvider();

    private IStringLocalizer<UiStrings> Text => _services.GetRequiredService<IStringLocalizer<UiStrings>>();

    /// <summary>Verifies management-hosted virtual devices publish device-scoped routes under their advertised or management address.</summary>
    [Fact]
    public void ForVirtualDevice_ManagementHosting_UsesDeviceScopedRoutes()
    {
        // Arrange
        var deviceId = HdHomeRunProxyIdentity.CreateDeviceId(Guid.NewGuid().ToString("N"));
        var hdHomeRun = new VirtualDeviceSettingsModel { Id = VirtualDeviceId.New(), Kind = "hdhomerun", ExternalDeviceId = deviceId.ToLowerInvariant(), AdvertisedBaseUrl = "https://tv.example/lineup" };
        var deviceRoot = $"https://tv.example/lineup/hdhomerun/{deviceId}/";
        var link = new VirtualDeviceSettingsModel { Id = VirtualDeviceId.New(), Kind = LineupLinkProtocol.AdapterKind };
        var m3u = new VirtualDeviceSettingsModel
        {
            Id = VirtualDeviceId.New(),
            Kind = M3uVirtualTunerDriver.AdapterKind,
            AdapterConfiguration = JsonSerializer.SerializeToElement(new M3uOutputConfiguration { AdvertisedBaseUrl = "https://tv.example" })
        };
        var webPlayer = new VirtualDeviceSettingsModel { Id = VirtualDeviceId.New(), Kind = WebPlayerVirtualTunerDriver.AdapterKind };

        // Act
        var hdHomeRunEndpoints = ApiEndpointCatalog.ForVirtualDevice(hdHomeRun, ManagementBase, Text);
        var linkEndpoint = Assert.Single(ApiEndpointCatalog.ForVirtualDevice(link, ManagementBase, Text));
        var playlist = Assert.Single(ApiEndpointCatalog.ForVirtualDevice(m3u, ManagementBase, Text));
        var cmaf = Assert.Single(ApiEndpointCatalog.ForVirtualDevice(webPlayer, ManagementBase, Text));

        // Assert
        Assert.Equal(
            [
                ("device", deviceRoot, null),
                ("discover", deviceRoot + "discover.json", deviceRoot + "discover.json"),
                ("lineup-json", deviceRoot + "lineup.json", deviceRoot + "lineup.json"),
                ("lineup-m3u", deviceRoot + "lineup.m3u", deviceRoot + "lineup.m3u")
            ],
            hdHomeRunEndpoints.Select(endpoint => (endpoint.Key, endpoint.Url, endpoint.OpenUrl)));
        Assert.Equal($"http://lineup.local:8080/app/api/lineup-link/v2/virtual-devices/{link.Id.Value:D}/", linkEndpoint.Url);
        Assert.Null(linkEndpoint.OpenUrl);
        Assert.Equal($"https://tv.example/m3u/{m3u.Id.Value:D}/playlist.m3u", playlist.Url);
        Assert.Equal(playlist.Url, playlist.OpenUrl);
        Assert.Equal(("cmaf-start", "http://lineup.local:8080/app/api/stream/cmaf/start/{channel}"), (cmaf.Key, cmaf.Url));
        Assert.Null(cmaf.OpenUrl);
        Assert.All(hdHomeRunEndpoints.Append(linkEndpoint).Append(playlist).Append(cmaf), endpoint => Assert.False(string.IsNullOrWhiteSpace(endpoint.Label)));
    }

    /// <summary>Verifies dedicated listeners publish routes at their client-facing root and hide endpoints until that address is valid or when disabled.</summary>
    [Fact]
    public void ForVirtualDevice_DedicatedHosting_UsesListenerRootOrNothing()
    {
        // Arrange
        VirtualDeviceSettingsModel Dedicated(string kind, string address) => new()
        {
            Id = VirtualDeviceId.New(),
            Kind = kind,
            UseDedicatedListener = true,
            ListenerAddresses = address,
            ListenerPort = 8600,
            AdvertisedBaseUrl = "https://ignored.example/"
        };
        var hdHomeRun = Dedicated("hdhomerun", "tv.local");
        var link = Dedicated(LineupLinkProtocol.AdapterKind, "tv.local");
        var m3u = Dedicated(M3uVirtualTunerDriver.AdapterKind, "tv.local");
        var webPlayer = Dedicated(WebPlayerVirtualTunerDriver.AdapterKind, "tv.local");
        var incomplete = Dedicated(M3uVirtualTunerDriver.AdapterKind, string.Empty);
        var disabled = Dedicated("hdhomerun", "tv.local");
        disabled.Enabled = false;

        // Act
        var device = ApiEndpointCatalog.ForVirtualDevice(hdHomeRun, ManagementBase, Text)[0];
        var linkEndpoint = Assert.Single(ApiEndpointCatalog.ForVirtualDevice(link, ManagementBase, Text));
        var playlist = Assert.Single(ApiEndpointCatalog.ForVirtualDevice(m3u, ManagementBase, Text));
        var cmaf = Assert.Single(ApiEndpointCatalog.ForVirtualDevice(webPlayer, ManagementBase, Text));

        // Assert
        Assert.Equal("http://tv.local:8600/", device.Url);
        Assert.Equal("http://tv.local:8600/media/start/{channel}", cmaf.Url);
        Assert.Equal($"http://tv.local:8600/api/lineup-link/v2/virtual-devices/{link.Id.Value:D}/", linkEndpoint.Url);
        Assert.Equal("http://tv.local:8600/playlist.m3u", playlist.Url);
        Assert.Empty(ApiEndpointCatalog.ForVirtualDevice(incomplete, ManagementBase, Text));
        Assert.Empty(ApiEndpointCatalog.ForVirtualDevice(disabled, ManagementBase, Text));
    }

    /// <summary>Verifies guide outputs publish the global, key-based and stable-ID routes with browser view and download variants.</summary>
    [Fact]
    public void ForGuideOutput_Outputs_PublishPrimaryAndStableIdRoutes()
    {
        // Arrange
        var global = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = XmltvGuideOutputDriver.AdapterKind, IsBuiltIn = true };
        var custom = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = XmltvGuideOutputDriver.AdapterKind, Key = "kids guide" };
        var keyless = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = XmltvGuideOutputDriver.AdapterKind };
        var disabled = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = XmltvGuideOutputDriver.AdapterKind, Key = "off", Enabled = false };

        // Act
        var globalEndpoint = Assert.Single(ApiEndpointCatalog.ForGuideOutput(global, ManagementBase, Text));
        var customEndpoints = ApiEndpointCatalog.ForGuideOutput(custom, ManagementBase, Text);
        var keylessEndpoint = Assert.Single(ApiEndpointCatalog.ForGuideOutput(keyless, ManagementBase, Text));

        // Assert
        Assert.Equal(("primary", "http://lineup.local:8080/app/api/xmltv"), (globalEndpoint.Key, globalEndpoint.Url));
        Assert.Equal("http://lineup.local:8080/app/api/xmltv?download=false", globalEndpoint.OpenUrl);
        Assert.Equal("http://lineup.local:8080/app/api/xmltv?download=true", globalEndpoint.DownloadUrl);
        Assert.Equal(
            [
                ("primary", "http://lineup.local:8080/app/api/guide-outputs/kids%20guide"),
                ("stable-id", $"http://lineup.local:8080/app/api/guide-outputs/{custom.Id}")
            ],
            customEndpoints.Select(endpoint => (endpoint.Key, endpoint.Url)));
        Assert.Equal("stable-id", keylessEndpoint.Key);
        Assert.Empty(ApiEndpointCatalog.ForGuideOutput(disabled, ManagementBase, Text));
    }

    /// <inheritdoc />
    public void Dispose() => _services.Dispose();
}
