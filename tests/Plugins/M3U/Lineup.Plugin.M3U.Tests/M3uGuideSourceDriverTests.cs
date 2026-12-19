using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Guides;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies the M3U XMLTV guide source's URL selection, tvg-id channel identity, filtering, decompression and settings.</summary>
public sealed class M3uGuideSourceDriverTests
{
    private const string PlaylistUrl = "https://provider.test/get.php?username=user&password=secret";
    private const string AdvertisedGuide = "https://provider.test/xmltv.php?username=user&password=secret";
    private const string Guide = """
        <tv>
          <channel id="news.us"><display-name>News</display-name><lcn>7</lcn></channel>
          <channel id="other.us"><display-name>Other</display-name></channel>
          <programme start="20261218100000 +0000" stop="20261218110000 +0000" channel="news.us"><title>Bulletin</title></programme>
          <programme start="20261218100000 +0000" stop="20261218110000 +0000" channel="other.us"><title>Elsewhere</title></programme>
        </tv>
        """;

    /// <summary>Verifies an advertised gzip guide imports only playlist channels, keyed so they bind to the physical channels' provider keys.</summary>
    [Fact]
    public async Task Refresh_AdvertisedGzipGuide_ImportsMatchingChannelsByTvgId()
    {
        // Arrange
        var physicalHandler = new StubHttpHandler().OnText(PlaylistUrl, Playlist(AdvertisedGuide));
        var guideHandler = new StubHttpHandler().On(AdvertisedGuide, Gzip(Guide), "application/octet-stream");
        var (resolver, devices) = CreateDevices(physicalHandler, 2);
        var driver = new M3uGuideSourceDriver(resolver, _ => guideHandler);
        var source = await driver.CreateAsync(GuideSourceId.New(), Adapter(new M3uGuideConfiguration()), devices.Select(device => device.Snapshot.Id).ToArray(), TestContext.Current.CancellationToken);
        var physicalKey = (await devices[0].RefreshLineupAsync(TestContext.Current.CancellationToken))[0].Id.ProviderKey;

        // Act
        var import = await source.RefreshAsync(TestContext.Current.CancellationToken);

        // Assert
        var channel = Assert.Single(import.Channels);
        Assert.Equal(physicalKey, channel.Id.ProviderKey);
        Assert.Equal(source.Id, channel.Id.GuideSourceId);
        Assert.Equal("7", channel.Number);
        Assert.Equal("Bulletin", Assert.Single(import.Programs).Title);
        Assert.Single(guideHandler.Requests);
    }

    /// <summary>Verifies an explicit guide URL replaces advertised guides, sends the configured user agent and can import every channel.</summary>
    [Fact]
    public async Task Refresh_ExplicitUrlAndImportAll_ImportsEveryChannel()
    {
        // Arrange
        const string explicitGuide = "https://epg.test/guide.xml";
        var (resolver, devices) = CreateDevices(new StubHttpHandler().OnText(PlaylistUrl, Playlist(AdvertisedGuide)), 1);
        var guideHandler = new StubHttpHandler().On(explicitGuide, Encoding.UTF8.GetBytes(Guide), "application/xml");
        var driver = new M3uGuideSourceDriver(resolver, _ => guideHandler);
        var configuration = new M3uGuideConfiguration { GuideUrl = explicitGuide, UserAgent = "Guide/1", ImportAllChannels = true };
        var source = await driver.CreateAsync(GuideSourceId.New(), Adapter(configuration), [devices[0].Snapshot.Id], TestContext.Current.CancellationToken);

        // Act
        var import = await source.RefreshAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["news.us", "other.us"], import.Channels.Select(channel => channel.Id.ProviderKey));
        Assert.Equal(2, import.Programs.Count);
        var request = Assert.Single(guideHandler.Requests);
        Assert.Equal(explicitGuide, request.RequestUri!.AbsoluteUri);
        Assert.Equal("Guide/1", string.Join(' ', request.Headers.UserAgent));
    }

    /// <summary>Verifies missing guide URLs and unmatched guides fail with actionable errors that do not expose credentials.</summary>
    [Theory]
    [InlineData(null, "No XMLTV guide URL")]
    [InlineData(AdvertisedGuide, "tvg-id")]
    public async Task Refresh_NoUsableGuide_ThrowsInvalidData(string? advertised, string expected)
    {
        // Arrange
        const string unmatched = "<tv><channel id=\"x\"><display-name>X</display-name></channel></tv>";
        var (resolver, devices) = CreateDevices(new StubHttpHandler().OnText(PlaylistUrl, Playlist(advertised)), 1);
        var driver = new M3uGuideSourceDriver(resolver, _ => new StubHttpHandler().On(AdvertisedGuide, Encoding.UTF8.GetBytes(unmatched)));
        var source = await driver.CreateAsync(GuideSourceId.New(), Adapter(new M3uGuideConfiguration()), [devices[0].Snapshot.Id], TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(() => source.RefreshAsync(TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<InvalidDataException>(exception);
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies creation rejects physical devices that are not M3U playlist inputs.</summary>
    [Fact]
    public async Task Create_NonM3uDevice_Throws()
    {
        // Arrange
        var other = new OtherDevice();
        var driver = new M3uGuideSourceDriver(new Resolver([other]), _ => new StubHttpHandler());

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await driver.CreateAsync(GuideSourceId.New(), Adapter(new M3uGuideConfiguration()), [other.Snapshot.Id], TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.True(driver.SupportsPhysicalAdapter(M3uPhysicalTunerDriver.DriverKind));
        Assert.False(driver.SupportsPhysicalAdapter("hdhomerun"));
    }

    /// <summary>Verifies the guide URL is validated, never returned, and preserved across unrelated edits.</summary>
    [Fact]
    public void Settings_GuideUrl_IsValidatedSecretAndPreserved()
    {
        // Arrange
        var driver = new M3uGuideSourceDriver(new Resolver([]), _ => new StubHttpHandler());
        var configuration = Adapter(new M3uGuideConfiguration { GuideUrl = AdvertisedGuide });

        // Act
        var invalid = driver.Validate(Adapter(new M3uGuideConfiguration { GuideUrl = "ftp://epg.test/guide.xml" }));
        var settings = driver.GetSettings(configuration);
        var applied = driver.ApplySettings(configuration, [new AdapterSettingEdit { Key = "importAllChannels", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(true) }]);
        var cleared = driver.ApplySettings(configuration, [new AdapterSettingEdit { Key = "guideUrl", Action = AdapterSettingEditAction.Clear }]);

        // Assert
        Assert.Single(invalid);
        Assert.Empty(driver.Validate(driver.CreateDefaultConfiguration(GuideSourceId.New())));
        Assert.True(Assert.Single(settings.Values, value => value.Key == "guideUrl").HasValue);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(settings), StringComparison.Ordinal);
        Assert.Equal(new M3uGuideConfiguration { GuideUrl = AdvertisedGuide, ImportAllChannels = true }, M3uGuideConfiguration.Read(applied.Configuration!.Configuration));
        Assert.Null(M3uGuideConfiguration.Read(cleared.Configuration!.Configuration).GuideUrl);
    }

    private static (Resolver Resolver, M3uPhysicalTunerDevice[] Devices) CreateDevices(StubHttpHandler handler, int count)
    {
        var configuration = new M3uPhysicalConfiguration { PlaylistUrl = PlaylistUrl };
        var devices = Enumerable.Range(0, count)
            .Select(_ => new M3uPhysicalTunerDevice(PhysicalDeviceId.New(), "Provider", configuration, new M3uHttpClient(configuration, handler), new NetworkStreamAcquisition(new RejectingProcessFactory())))
            .ToArray();
        return (new Resolver(devices), devices);
    }

    private static string Playlist(string? guideUrl)
    {
        var header = guideUrl is null ? "#EXTM3U" : $"#EXTM3U url-tvg=\"{guideUrl}\"";
        return $"{header}\n#EXTINF:-1 tvg-id=\"news.us\",News\nhttp://stream.test/news.ts\n#EXTINF:-1,Unlisted\nhttp://stream.test/unlisted.ts\n";
    }

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }
        return output.ToArray();
    }

    private static AdapterConfiguration Adapter(M3uGuideConfiguration configuration) => new(M3uGuideSourceDriver.DriverKind, JsonSerializer.SerializeToElement(configuration));

    /// <summary>Resolves a fixed set of active physical devices.</summary>
    private sealed class Resolver(IReadOnlyList<IPhysicalTunerDevice> devices) : IPhysicalDeviceResolver
    {
        /// <inheritdoc />
        public IReadOnlyList<IPhysicalTunerDevice> Devices => devices;

        /// <inheritdoc />
        public IPhysicalTunerDevice GetRequired(PhysicalDeviceId deviceId) => devices.Single(device => device.Snapshot.Id == deviceId);
    }

    /// <summary>Represents a physical device from another adapter family.</summary>
    private sealed class OtherDevice : IPhysicalTunerDevice
    {
        /// <inheritdoc />
        public PhysicalDeviceSnapshot Snapshot { get; } = new() { Id = PhysicalDeviceId.New(), Kind = "hdhomerun", Name = "Tuner", Capacity = new(2) };

        /// <inheritdoc />
        public Task<IReadOnlyList<PhysicalSourceChannel>> RefreshLineupAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        /// <inheritdoc />
        public ValueTask<IPhysicalStreamLease> OpenStreamAsync(PhysicalStreamRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
