using System.Text.Json;
using Lineup.App.Web.Controllers;
using Lineup.Plugin.M3U;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Controllers;

/// <summary>Verifies management-hosted M3U playlist outputs and their streams.</summary>
public sealed class M3uOutputControllerTests
{
    private static readonly VirtualDeviceId _deviceId = new(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));

    /// <summary>Verifies playlist links use the request root, or the advertised base URL when configured, with the device-scoped stream path.</summary>
    [Theory]
    [InlineData(null, "http://lineup.local:5000/m3u/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb/stream/2.1")]
    [InlineData("https://tv.example/lineup", "https://tv.example/lineup/m3u/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb/stream/2.1")]
    public async Task GetPlaylistAsync_ManagementHosted_LinksStreamsBelowOutputRoot(string? advertisedBaseUrl, string expectedStream)
    {
        // Arrange
        var routes = Substitute.For<IStreamingRouteResolver>();
        routes.GetVirtualLineupAsync(_deviceId, Arg.Any<CancellationToken>()).Returns(
            [new ResolvedVirtualChannel("2.1", "News", [])]);
        var configuration = new M3uOutputConfiguration { AdvertisedBaseUrl = advertisedBaseUrl, GuideUrl = "https://tv.example/api/xmltv" };
        var controller = CreateController(configuration, routes: routes);
        controller.Request.Scheme = "http";
        controller.Request.Host = new HostString("lineup.local", 5000);

        // Act
        var result = await controller.GetPlaylistAsync(_deviceId.Value, TestContext.Current.CancellationToken);

        // Assert
        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal(M3uOutputPlaylistBuilder.PlaylistMediaType + "; charset=utf-8", content.ContentType);
        var lines = content.Content!.Split('\n');
        Assert.StartsWith("#EXTM3U url-tvg=\"https://tv.example/api/xmltv\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("tvg-chno=\"2.1\"", lines[1], StringComparison.Ordinal);
        Assert.Equal(expectedStream, lines[2]);
    }

    /// <summary>Verifies dedicated, disabled and other-kind outputs are not served by the management host.</summary>
    [Theory]
    [InlineData("dedicated")]
    [InlineData("disabled")]
    [InlineData("other-kind")]
    public async Task Endpoints_UnavailableOutput_ReturnNotFoundWithoutSourceWork(string state)
    {
        // Arrange
        var routes = Substitute.For<IStreamingRouteResolver>();
        var streams = Substitute.For<IVirtualMpegTsOutputService>();
        var controller = CreateController(new M3uOutputConfiguration(), state: state, routes: routes, streams: streams);

        // Act
        var playlist = await controller.GetPlaylistAsync(_deviceId.Value, TestContext.Current.CancellationToken);
        var stream = await controller.GetStreamAsync(_deviceId.Value, "2.1", TestContext.Current.CancellationToken);

        // Assert
        Assert.IsType<NotFoundObjectResult>(playlist);
        Assert.IsType<NotFoundObjectResult>(stream);
        Assert.Empty(routes.ReceivedCalls());
        Assert.Empty(streams.ReceivedCalls());
    }

    /// <summary>Verifies streams are registered while copied and unregistered afterward.</summary>
    [Fact]
    public async Task GetStreamAsync_Success_CopiesMpegTsAndTracksActiveStream()
    {
        // Arrange
        var registry = Substitute.For<IActiveStreamRegistry>();
        var startup = Substitute.For<IStreamStartupLease>();
        ActiveStreamSnapshot? registered = null;
        registry.TryBeginStartup(Arg.Any<int>(), Arg.Any<Action>()).Returns(startup);
        startup.TryRegister(Arg.Any<ActiveStreamSnapshot>(), Arg.Any<Action>()).Returns(call =>
        {
            registered = call.Arg<ActiveStreamSnapshot>();
            return true;
        });
        var streams = Substitute.For<IVirtualMpegTsOutputService>();
        var media = new MediaProbeResult([], null);
        streams.OpenAsync(_deviceId, "2.1", Arg.Any<CancellationToken>()).Returns(
            new VirtualMpegTsOutput(new MemoryStream([7, 8, 9]), media, media, new VirtualTranscodeProfile(), new ActiveStreamFlowContext { VirtualDeviceId = _deviceId }));
        var controller = CreateController(new M3uOutputConfiguration(), streams: streams, activeStreams: registry);
        using var body = new MemoryStream();
        controller.Response.Body = body;

        // Act
        var result = await controller.GetStreamAsync(_deviceId.Value, "2.1", TestContext.Current.CancellationToken);

        // Assert
        Assert.IsType<EmptyResult>(result);
        Assert.Equal(M3uOutputPlaylistBuilder.StreamMediaType, controller.Response.ContentType);
        Assert.Equal(new byte[] { 7, 8, 9 }, body.ToArray());
        var active = Assert.IsType<ActiveStreamSnapshot>(registered);
        Assert.Single(registry.ReceivedCalls(), call => call.GetMethodInfo().Name == "Unregister" && Equals(call.GetArguments()[0], active.SessionId));
    }

    /// <summary>Verifies exhausted stream capacity rejects requests before any source is opened.</summary>
    [Fact]
    public async Task GetStreamAsync_StreamLimit_ReturnsTooManyRequestsWithoutSourceWork()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();
        registry.Register(new ActiveStreamSnapshot("existing", "1", HostedStreamFormat.MpegTs, DateTime.UtcNow, null, []));
        var streams = Substitute.For<IVirtualMpegTsOutputService>();
        var controller = CreateController(new M3uOutputConfiguration(), streams: streams, activeStreams: registry, maximum: 1);

        // Act
        var result = await controller.GetStreamAsync(_deviceId.Value, "2.1", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(streams.ReceivedCalls());
    }

    /// <summary>Verifies source failures map to safe HTTP errors without registering a stream.</summary>
    [Fact]
    public async Task GetStreamAsync_SourceError_ReturnsBadGatewayWithSafeMessage()
    {
        // Arrange
        var physicalId = PhysicalDeviceId.New();
        var failure = StreamAcquisitionException.Create(
        [
            new StreamAcquisitionCandidateFailure
            {
                DeviceId = physicalId,
                ChannelId = new(physicalId, "news"),
                Category = PhysicalStreamFailureCategory.Error,
                Code = "test_source_failure",
                Message = "Safe source failure.",
                Retryable = false
            }
        ], [new IOException("Sensitive source diagnostic.")]);
        var streams = Substitute.For<IVirtualMpegTsOutputService>();
        streams.OpenAsync(_deviceId, "2.1", Arg.Any<CancellationToken>()).Returns(Task.FromException<VirtualMpegTsOutput>(failure));
        var registry = new ActiveStreamRegistry();
        var controller = CreateController(new M3uOutputConfiguration(), streams: streams, activeStreams: registry);

        // Act
        var result = await controller.GetStreamAsync(_deviceId.Value, "2.1", TestContext.Current.CancellationToken);

        // Assert
        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status502BadGateway, response.StatusCode);
        var text = JsonSerializer.Serialize(response.Value);
        Assert.Contains(failure.Message, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Sensitive source diagnostic.", text, StringComparison.Ordinal);
        Assert.Empty(registry.GetActiveStreams());
    }

    private static M3uOutputController CreateController(
        M3uOutputConfiguration configuration,
        string state = "management",
        IStreamingRouteResolver? routes = null,
        IVirtualMpegTsOutputService? streams = null,
        IActiveStreamRegistry? activeStreams = null,
        int maximum = 0)
    {
        var settings = Substitute.For<ILineupSettingsService>();
        settings.Settings.Returns(new LineupSettings
        {
            MaximumConcurrentStreams = maximum,
            Streaming = new StreamingConfiguration
            {
                VirtualDevices =
                [
                    new VirtualDeviceDefinition
                    {
                        Id = _deviceId,
                        Name = "Playlist",
                        Enabled = state != "disabled",
                        Hosting = state == "dedicated" ? new VirtualOutputHostingDefinition { WorkerPolicyKey = "worker" } : null,
                        Adapter = new AdapterConfiguration(
                            state == "other-kind" ? "hdhomerun" : M3uVirtualTunerDriver.AdapterKind,
                            JsonSerializer.SerializeToElement(configuration))
                    }
                ]
            }
        });
        return new M3uOutputController(
            settings,
            routes ?? Substitute.For<IStreamingRouteResolver>(),
            streams ?? Substitute.For<IVirtualMpegTsOutputService>(),
            activeStreams ?? new ActiveStreamRegistry(),
            NullLogger<M3uOutputController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }
}
