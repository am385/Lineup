using System.Globalization;
using System.Text.Json;
using Lineup.App.Web.Services;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Plugin.GuideOutputs.Json.Plugin;
using Lineup.Plugin.GuideOutputs.Xmltv.Plugin;
using Lineup.Plugin.LineupLink.Protocol;
using Lineup.Plugin.LineupLink.Virtual;
using Lineup.Plugin.M3U;
using Lineup.Plugin.SiliconDust.HDHomeRun.VirtualTuner;
using Lineup.Plugin.WebPlayer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies the standardized API endpoints shown for each output follow its hosting mode and the routes that serve it.</summary>
public sealed class ApiEndpointCatalogTests : IDisposable
{
    private static readonly Uri ManagementBase = new("http://lineup.local:8080/app/");
    private static readonly IVirtualTunerDriver _hdHomeRun = new HdHomeRunVirtualTunerDriver();
    private static readonly IVirtualTunerDriver _lineupLink = new LineupLinkVirtualTunerDriver();
    private static readonly IVirtualTunerDriver _m3u = new M3uVirtualTunerDriver();
    private static readonly IVirtualTunerDriver _webPlayer = new WebPlayerVirtualTunerDriver();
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
        var hdHomeRunEndpoints = ApiEndpointCatalog.ForVirtualDevice(hdHomeRun, ManagementBase, _hdHomeRun);
        var linkEndpoints = ApiEndpointCatalog.ForVirtualDevice(link, ManagementBase, _lineupLink);
        var playlistEndpoints = ApiEndpointCatalog.ForVirtualDevice(m3u, ManagementBase, _m3u);
        var cmafEndpoints = ApiEndpointCatalog.ForVirtualDevice(webPlayer, ManagementBase, _webPlayer);

        // Assert
        var linkEndpoint = Assert.Single(linkEndpoints);
        var playlist = Assert.Single(playlistEndpoints);
        var cmaf = Assert.Single(cmafEndpoints);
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
        Assert.Equal(ApiEndpointCapabilities.Copy | ApiEndpointCapabilities.RequiresAccessGrant, linkEndpoint.Capabilities);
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
        var hdHomeRunEndpoints = ApiEndpointCatalog.ForVirtualDevice(hdHomeRun, ManagementBase, _hdHomeRun);
        var linkEndpoints = ApiEndpointCatalog.ForVirtualDevice(link, ManagementBase, _lineupLink);
        var playlist = ApiEndpointCatalog.ForVirtualDevice(m3u, ManagementBase, _m3u);
        var cmaf = ApiEndpointCatalog.ForVirtualDevice(webPlayer, ManagementBase, _webPlayer);
        var incompleteEndpoints = ApiEndpointCatalog.ForVirtualDevice(incomplete, ManagementBase, _m3u);
        var disabledEndpoints = ApiEndpointCatalog.ForVirtualDevice(disabled, ManagementBase, _hdHomeRun);

        // Assert
        Assert.Equal(
            ["http://tv.local:8600/", "http://tv.local:8600/discover.json", "http://tv.local:8600/lineup.json", "http://tv.local:8600/lineup.m3u"],
            hdHomeRunEndpoints.Select(endpoint => endpoint.Url));
        Assert.Equal("http://tv.local:8600/media/start/{channel}", Assert.Single(cmaf).Url);
        Assert.Equal($"http://tv.local:8600/api/lineup-link/v2/virtual-devices/{link.Id.Value:D}/", Assert.Single(linkEndpoints).Url);
        Assert.Equal("http://tv.local:8600/playlist.m3u", Assert.Single(playlist).Url);
        Assert.Empty(incompleteEndpoints);
        Assert.Empty(disabledEndpoints);
    }

    /// <summary>Verifies the HDHomeRun driver rejects a bad external ID even when the listener address itself is valid.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForVirtualDevice_InvalidHdHomeRunId_HidesEndpoints(bool dedicated)
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel
        {
            Id = VirtualDeviceId.New(),
            Kind = _hdHomeRun.Kind,
            ExternalDeviceId = "BADID",
            UseDedicatedListener = dedicated,
            ListenerAddresses = "tv.local",
            ListenerPort = 8600
        };

        // Act
        var endpoints = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, _hdHomeRun);

        // Assert
        Assert.Empty(endpoints);
    }

    /// <summary>Verifies a plugin that cannot describe in-progress edits hides its endpoints instead of failing the Settings render.</summary>
    [Fact]
    public void ForVirtualDevice_DriverThrows_HidesEndpoints()
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel
        {
            Id = VirtualDeviceId.New(),
            Kind = "third-party",
            AdapterConfiguration = JsonSerializer.SerializeToElement(new { Edit = "partial" })
        };
        var driver = Substitute.For<IVirtualTunerDriver>();
        driver.Kind.Returns(device.Kind);
        driver.GetApiEndpoints(Arg.Any<VirtualDeviceId>(), Arg.Any<AdapterConfiguration>()).Returns(_ => throw new FormatException("Partial edit."));

        // Act
        var endpoints = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, driver);

        // Assert
        Assert.Empty(endpoints);
    }

    /// <summary>Verifies a valid public URL override does not make an incomplete listener usable.</summary>
    [Theory]
    [InlineData("localhost", 0)]
    [InlineData(" , ", 8600)]
    public void ForVirtualDevice_IncompleteBindingWithPublicOverride_HidesEndpoints(string addresses, int port)
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel
        {
            Id = VirtualDeviceId.New(),
            Kind = _webPlayer.Kind,
            UseDedicatedListener = true,
            ListenerAddresses = addresses,
            ListenerPort = port,
            PublishedPort = 8601,
            OverridePublicBaseUri = true,
            PublicBaseUri = "https://worker.example/gateway"
        };

        // Act
        var endpoints = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, _webPlayer);

        // Assert
        Assert.Empty(endpoints);
    }

    /// <summary>Verifies Lineup Link advertises its edited base but does not publish an incomplete instance.</summary>
    [Fact]
    public void ForVirtualDevice_LineupLink_UsesAdvertisedBaseOnlyForConfiguredInstance()
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel { Id = VirtualDeviceId.New(), Kind = _lineupLink.Kind, LinkPublicBaseUrl = "https://link.example/proxy" };

        // Act
        var configured = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, _lineupLink);
        device.LinkInstanceId = Guid.Empty;
        var incomplete = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, _lineupLink);

        // Assert
        Assert.Equal($"https://link.example/proxy/api/lineup-link/v2/virtual-devices/{device.Id.Value:D}/", Assert.Single(configured).Url);
        Assert.Empty(incomplete);
    }

    /// <summary>Verifies an unrecognized adapter's descriptors determine paths, actions, and advertised and dedicated bases.</summary>
    [Theory]
    [InlineData(false, "https://published.example/reverse/protocol/v2/document", "https://published.example/reverse/protocol/v2/document?format=raw")]
    [InlineData(true, "https://worker.example/gateway/native/document", "https://worker.example/gateway/native/document?format=raw")]
    public void ForVirtualDevice_ExternalDriver_ResolvesDescriptorWithoutAdapterKnowledge(bool dedicated, string url, string downloadUrl)
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel
        {
            Id = VirtualDeviceId.New(),
            Kind = "third-party",
            AdapterConfiguration = JsonSerializer.SerializeToElement(new { Edit = "current" }),
            UseDedicatedListener = dedicated,
            ListenerPort = 8600,
            OverridePublicBaseUri = true,
            PublicBaseUri = "https://worker.example/gateway"
        };
        var driver = Substitute.For<IVirtualTunerDriver>();
        driver.Kind.Returns(device.Kind);
        driver.GetApiEndpoints(device.Id, Arg.Is<AdapterConfiguration>(adapter => adapter.Configuration.GetProperty("Edit").GetString() == "current")).Returns(new VirtualOutputApiEndpoints
        {
            AdvertisedBaseUrl = "https://published.example/reverse",
            ManagementRootPath = "protocol/v2/",
            DedicatedRootPath = "native",
            Endpoints =
            [
                new() { Key = "document", Label = "Client document", RelativePath = "document", Capabilities = ApiEndpointCapabilities.Download, DownloadQuery = "format=raw" }
            ]
        });

        // Act
        var endpoints = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, driver);
        var missing = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, null);

        // Assert
        var endpoint = Assert.Single(endpoints);
        Assert.Equal(("document", "Client document", url, downloadUrl), (endpoint.Key, endpoint.Label, endpoint.Url, endpoint.DownloadUrl));
        Assert.Null(endpoint.OpenUrl);
        Assert.Equal(ApiEndpointCapabilities.Download, endpoint.Capabilities);
        Assert.Empty(missing);
    }

    /// <summary>Verifies the plugin satellite assemblies supply endpoint text for the rendering culture.</summary>
    [Fact]
    public void ForVirtualDevice_SpanishUi_UsesPluginTranslations()
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel { Id = VirtualDeviceId.New(), Kind = _webPlayer.Kind };
        var originalCulture = CultureInfo.CurrentUICulture;
        IReadOnlyList<ApiEndpoint> translated;

        // Act
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es");
            translated = ApiEndpointCatalog.ForVirtualDevice(device, ManagementBase, _webPlayer);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }

        // Assert
        var endpoint = Assert.Single(translated);
        Assert.Equal("Iniciar una sesi\u00f3n de transmisi\u00f3n", endpoint.Label);
        Assert.NotNull(endpoint.Description);
    }

    /// <summary>Verifies guide outputs publish the global, key-based and stable-ID routes with browser view and download variants.</summary>
    [Theory]
    [InlineData(XmltvGuideOutputDriver.AdapterKind)]
    [InlineData(JsonGuideOutputDriver.AdapterKind)]
    public void ForGuideOutput_Outputs_PublishPrimaryAndStableIdRoutes(string kind)
    {
        // Arrange
        var global = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = XmltvGuideOutputDriver.AdapterKind, IsBuiltIn = true };
        var custom = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = kind, Key = "kids_guide" };
        var keyless = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = kind };
        var invalidKey = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = kind, Key = ".." };
        var disabled = new GuideOutputSettingsModel { Id = GuideOutputId.New(), Kind = kind, Key = "off", Enabled = false };

        // Act
        var globalEndpoint = Assert.Single(ApiEndpointCatalog.ForGuideOutput(global, ManagementBase, Text));
        var customEndpoints = ApiEndpointCatalog.ForGuideOutput(custom, ManagementBase, Text);
        var keylessEndpoint = Assert.Single(ApiEndpointCatalog.ForGuideOutput(keyless, ManagementBase, Text));
        var invalidKeyEndpoints = ApiEndpointCatalog.ForGuideOutput(invalidKey, ManagementBase, Text);
        var disabledEndpoints = ApiEndpointCatalog.ForGuideOutput(disabled, ManagementBase, Text);

        // Assert
        Assert.Equal(("primary", "http://lineup.local:8080/app/api/xmltv"), (globalEndpoint.Key, globalEndpoint.Url));
        Assert.Equal("http://lineup.local:8080/app/api/xmltv?download=false", globalEndpoint.OpenUrl);
        Assert.Equal("http://lineup.local:8080/app/api/xmltv?download=true", globalEndpoint.DownloadUrl);
        Assert.Equal(
            [
                ("primary", "http://lineup.local:8080/app/api/guide-outputs/kids_guide"),
                ("stable-id", $"http://lineup.local:8080/app/api/guide-outputs/{custom.Id}")
            ],
            customEndpoints.Select(endpoint => (endpoint.Key, endpoint.Url)));
        Assert.Equal("stable-id", keylessEndpoint.Key);
        Assert.Equal("stable-id", Assert.Single(invalidKeyEndpoints).Key);
        Assert.Empty(disabledEndpoints);
    }

    /// <inheritdoc />
    public void Dispose() => _services.Dispose();
}
