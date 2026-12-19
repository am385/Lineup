using System.Net;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies M3U lineup refresh, direct HTTP passthrough, media-process fallback, failure mapping and stream-slot accounting.</summary>
public sealed class M3uPhysicalTunerDeviceTests
{
    private const string PlaylistUrl = "https://provider.test/get.php?username=user&password=secret";

    /// <summary>Verifies progressive MPEG-TS is relayed byte-for-byte with entry HTTP options and without launching a media process.</summary>
    [Fact]
    public async Task Open_ProgressiveMpegTs_PassesThroughAndReleasesSlot()
    {
        // Arrange
        var body = TransportPackets(3);
        var handler = new StubHttpHandler()
            .OnText(PlaylistUrl, "#EXTM3U\n#EXTINF:-1 tvg-id=\"news.us\",News\n#EXTVLCOPT:http-user-agent=Entry/1\n#EXTVLCOPT:http-referrer=https://site.test/\nhttp://stream.test/live/1.ts\n")
            .On("http://stream.test/live/1.ts", body);
        var processes = new RejectingProcessFactory();
        using var device = CreateDevice(handler, processes, new M3uPhysicalConfiguration { PlaylistUrl = PlaylistUrl, UserAgent = "Lineup/3" });
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken));

        // Act
        var lease = await device.OpenStreamAsync(new PhysicalStreamRequest { ChannelId = channel.Id }, TestContext.Current.CancellationToken);
        var streaming = await device.RefreshStatusAsync(TestContext.Current.CancellationToken);
        var actual = new MemoryStream();
        await lease.Stream.CopyToAsync(actual, TestContext.Current.CancellationToken);
        await lease.DisposeAsync();
        var released = await device.RefreshStatusAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(body, actual.ToArray());
        Assert.Equal("video/mp2t", lease.ContentType);
        Assert.Empty(processes.Requests);
        var request = handler.Requests[^1];
        Assert.Equal("Entry/1", string.Join(' ', request.Headers.UserAgent));
        Assert.Equal("https://site.test/", request.Headers.Referrer!.AbsoluteUri);
        Assert.Equal("Lineup/3", string.Join(' ', handler.Requests[0].Headers.UserAgent));
        var receiver = Assert.Single(streaming.Receivers);
        Assert.True(receiver.IsStreaming);
        Assert.Equal("News", receiver.ChannelName);
        Assert.Empty(released.Receivers);
    }

    /// <summary>Verifies segmented and non-MPEG-TS sources are delegated to the media process, and a failed start releases the slot.</summary>
    [Theory]
    [InlineData("http://stream.test/live/1.m3u8", false)]
    [InlineData("http://stream.test/live/1", true)]
    [InlineData("rtsp://camera.test/live", false)]
    public async Task Open_NonProgressiveSource_UsesMediaProcess(string streamUrl, bool probesHttp)
    {
        // Arrange
        var handler = new StubHttpHandler()
            .OnText(PlaylistUrl, $"#EXTM3U\n#EXTINF:-1,Camera\n{streamUrl}\n")
            .On(streamUrl, "<html>not media</html>"u8.ToArray(), "text/html");
        var processes = new RejectingProcessFactory();
        using var device = CreateDevice(handler, processes, new M3uPhysicalConfiguration { PlaylistUrl = PlaylistUrl });
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken));

        // Act
        var exception = await Record.ExceptionAsync(async () => await device.OpenStreamAsync(new PhysicalStreamRequest { ChannelId = channel.Id }, TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<PhysicalStreamAcquisitionException>(exception);
        Assert.Equal(PhysicalStreamFailureCategory.Unavailable, failure.Category);
        Assert.True(failure.Retryable);
        Assert.Equal(streamUrl, Assert.Single(processes.Requests).Arguments[Array.IndexOf(processes.Requests[0].Arguments.ToArray(), "-i") + 1]);
        Assert.Equal(probesHttp ? 2 : 1, handler.Requests.Count);
        Assert.Empty((await device.RefreshStatusAsync(TestContext.Current.CancellationToken)).Receivers);
    }

    /// <summary>Verifies provider HTTP rejections map to safe acquisition categories.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, PhysicalStreamFailureCategory.InvalidInput, false)]
    [InlineData(HttpStatusCode.NotFound, PhysicalStreamFailureCategory.NotFound, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, PhysicalStreamFailureCategory.Unavailable, true)]
    public async Task Open_HttpFailure_MapsCategory(HttpStatusCode status, PhysicalStreamFailureCategory category, bool retryable)
    {
        // Arrange
        var handler = new StubHttpHandler()
            .OnText(PlaylistUrl, "#EXTM3U\n#EXTINF:-1,News\nhttp://stream.test/live/1.ts?token=private\n")
            .On("http://stream.test/live/1.ts?token=private", () => new HttpResponseMessage(status));
        using var device = CreateDevice(handler, new RejectingProcessFactory(), new M3uPhysicalConfiguration { PlaylistUrl = PlaylistUrl });
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken));

        // Act
        var exception = await Record.ExceptionAsync(async () => await device.OpenStreamAsync(new PhysicalStreamRequest { ChannelId = channel.Id }, TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<PhysicalStreamAcquisitionException>(exception);
        Assert.Equal(category, failure.Category);
        Assert.Equal(retryable, failure.Retryable);
        Assert.DoesNotContain("private", failure.Message, StringComparison.Ordinal);
        Assert.Empty((await device.RefreshStatusAsync(TestContext.Current.CancellationToken)).Receivers);
    }

    /// <summary>Verifies the configured stream limit rejects acquisitions beyond capacity, and the lineup refreshes lazily before the first open.</summary>
    [Fact]
    public async Task Open_LimitReached_ThrowsCapacity()
    {
        // Arrange
        var handler = new StubHttpHandler()
            .OnText(PlaylistUrl, "#EXTM3U\n#EXTINF:-1 tvg-id=\"a\",A\nhttp://stream.test/a.ts\n#EXTINF:-1 tvg-id=\"b\",B\nhttp://stream.test/b.ts\n")
            .On("http://stream.test/a.ts", TransportPackets(2))
            .On("http://stream.test/b.ts", TransportPackets(2));
        var id = PhysicalDeviceId.New();
        using var device = CreateDevice(handler, new RejectingProcessFactory(), new M3uPhysicalConfiguration { PlaylistUrl = PlaylistUrl, MaximumStreams = 1 }, id);
        await using var first = await device.OpenStreamAsync(new PhysicalStreamRequest { ChannelId = new SourceChannelId(id, "a") }, TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(async () => await device.OpenStreamAsync(new PhysicalStreamRequest { ChannelId = new SourceChannelId(id, "b") }, TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<PhysicalStreamAcquisitionException>(exception);
        Assert.Equal(PhysicalStreamFailureCategory.Capacity, failure.Category);
        Assert.Equal(1, device.Snapshot.Capacity.TunerCount);
        Assert.Equal(new SourceChannelId(id, "a"), Assert.Single((await device.RefreshStatusAsync(TestContext.Current.CancellationToken)).Receivers).SourceChannelId);
    }

    /// <summary>Verifies diagnostic URIs and status never expose the credential-bearing playlist address.</summary>
    [Fact]
    public async Task Diagnostics_DoNotExposePlaylistCredentials()
    {
        // Arrange
        var handler = new StubHttpHandler().OnText(PlaylistUrl, "#EXTM3U url-tvg=\"https://guide.test/epg.xml\"\n#EXTINF:-1 tvg-id=\"news us\",News\nhttp://stream.test/1.ts\n");
        using var device = CreateDevice(handler, new RejectingProcessFactory(), new M3uPhysicalConfiguration { PlaylistUrl = PlaylistUrl });
        await device.RefreshLineupAsync(TestContext.Current.CancellationToken);

        // Act
        var uri = device.CreateDiagnosticUri("news us");
        var status = await device.RefreshStatusAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("m3u", uri.Scheme);
        Assert.EndsWith("/news%20us", uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal("provider.test", status.Details["playlistHost"]);
        Assert.DoesNotContain(status.Details.Values, value => value.Contains("secret", StringComparison.Ordinal));
        Assert.Equal(new Uri("https://guide.test/epg.xml"), device.GuideUrl);
    }

    private static M3uPhysicalTunerDevice CreateDevice(StubHttpHandler handler, IMediaProcessFactory processes, M3uPhysicalConfiguration configuration, PhysicalDeviceId? id = null) =>
        new(id ?? PhysicalDeviceId.New(), "Provider", configuration, new M3uHttpClient(configuration, handler), new NetworkStreamAcquisition(processes));

    private static byte[] TransportPackets(int count)
    {
        var bytes = new byte[188 * count];
        for (var index = 0; index < count; index++)
        {
            bytes[index * 188] = 0x47;
            bytes[(index * 188) + 1] = (byte)index;
        }
        return bytes;
    }
}
