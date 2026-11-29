using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies delayed audio discovery and provisional cache handling without physical tuner hardware.</summary>
public sealed class MediaProbeServiceTests
{
    /// <summary>Verifies a first video-only observation is refreshed for unknown or advertised audio before selecting output tracks.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("AC4")]
    public async Task ProbeAsync_DelayedAudio_RefreshesIncompleteObservation(string? audioHint)
    {
        // Arrange
        var starts = 0;
        var service = CreateService(() => Interlocked.Increment(ref starts) == 1 ? VideoJson : AudioJson);
        var hints = audioHint is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["audioCodec"] = audioHint };

        // Act
        var result = await service.ProbeAsync(Descriptor(), UnusedAcquisition, "synthetic-source", hints, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, starts);
        Assert.Contains(result.Tracks, track => track.Type == MediaTrackType.Audio && track.Codec == "ac4");
        Assert.Equal(AudioDiscoveryStatus.Detected, result.AudioDiscovery);
    }

    /// <summary>Verifies an explicitly video-only source remains playable without requiring nonexistent audio.</summary>
    [Fact]
    public async Task ProbeAsync_DeclaredVideoOnly_DoesNotDemandAudio()
    {
        // Arrange
        var starts = 0;
        var service = CreateService(() => { Interlocked.Increment(ref starts); return VideoJson; });

        // Act
        var result = await service.ProbeAsync(Descriptor(), UnusedAcquisition, "synthetic-source",
            new Dictionary<string, string> { ["audioCodec"] = "none" }, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, starts);
        Assert.Single(result.Tracks);
        Assert.False(MediaProbeResultPolicy.HasAudio(result));
        Assert.Equal(AudioDiscoveryStatus.DeclaredAbsent, result.AudioDiscovery);
    }

    /// <summary>Verifies bounded video-only observations distinguish advertised missing audio from genuinely unknown availability.</summary>
    [Theory]
    [InlineData(null, AudioDiscoveryStatus.Unknown)]
    [InlineData("AC4", AudioDiscoveryStatus.ExpectedMissing)]
    public async Task ProbeAsync_AudioStillMissing_RetainsCompletenessStatus(string? audioHint, AudioDiscoveryStatus expectedStatus)
    {
        // Arrange
        var starts = 0;
        var service = CreateService(() => { Interlocked.Increment(ref starts); return VideoJson; });
        var hints = audioHint is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["audioCodec"] = audioHint };

        // Act
        var result = await service.ProbeAsync(Descriptor(), UnusedAcquisition, "synthetic-source", hints, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, starts);
        Assert.False(MediaProbeResultPolicy.HasAudio(result));
        Assert.Equal(expectedStatus, result.AudioDiscovery);
    }

    /// <summary>Verifies an unknown video-only shared result is not permanently cached as proof that audio does not exist.</summary>
    [Fact]
    public async Task ProbeAsync_UnknownAudio_UsesRefreshableSharedMetadata()
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var videoOnly = MediaProbeParser.Parse(VideoJson);
        graph.GetOrCreateAcquisitionMetadataAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<string>(),
            Arg.Any<Func<Stream, CancellationToken, Task<MediaProbeResult>>>(), Arg.Any<CancellationToken>()).Returns(videoOnly);
        graph.GetOrRefreshAcquisitionMetadataAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<string>(),
            Arg.Any<Func<Stream, CancellationToken, Task<MediaProbeResult>>>(), Arg.Any<AcquisitionMetadataRefreshPolicy<MediaProbeResult>>(), Arg.Any<CancellationToken>()).Returns(videoOnly);
        var service = new MediaProbeService(NullLogger<MediaProbeService>.Instance, Substitute.For<ITunerStreamMultiplexer>(), Substitute.For<IMediaProcessFactory>(), graph);

        // Act
        var result = await service.ProbeAsync(Descriptor(), UnusedAcquisition, "synthetic-source", new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(MediaProbeResultPolicy.HasAudio(result));
        await graph.Received(1).GetOrRefreshAcquisitionMetadataAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<string>(),
            Arg.Any<Func<Stream, CancellationToken, Task<MediaProbeResult>>>(),
            Arg.Is<AcquisitionMetadataRefreshPolicy<MediaProbeResult>>(policy => !policy.IsReusable(videoOnly)), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies viewers share the standard metadata observation, including tracks absent from reduced discovery.</summary>
    [Fact]
    public async Task ProbeAsync_AdvertisedHevc_CachesSecondaryAudioAndSubtitles()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance);
        var pipe = new System.IO.Pipelines.Pipe();
        await using var input = pipe.Reader.AsStream();
        var source = Substitute.For<IStreamSourceLease>();
        source.Stream.Returns(input);
        var descriptor = Descriptor() with { AdapterKind = "hdhomerun" };
        StreamAcquisitionFactory open = _ => ValueTask.FromResult(source);
        var hints = new Dictionary<string, string> { ["videoCodec"] = "HEVC", ["audioCodec"] = "AC4" };
        const string primaryTracks = """
            {"index":0,"id":"0x31","codec_type":"video","codec_name":"hevc","width":1920,"height":1080,"profile":"Main 10","level":153,"avg_frame_rate":"60/1","closed_captions":1},
            {"index":1,"id":"0x32","codec_type":"audio","codec_name":"ac4","channels":2,"sample_rate":"48000"}
            """;
        const string delayedTracks = """
            ,{"index":2,"id":"0x33","codec_type":"audio","codec_name":"ac3","channels":2,"sample_rate":"48000"},
            {"index":3,"id":"0x34","codec_type":"subtitle","codec_name":"dvb_subtitle"}
            """;
        const string captionFrame = """
            {"media_type":"video","stream_index":0,"side_data_list":[{"side_data_type":"ATSC A53 Part 4 Closed Captions"}]}
            """;
        var multiplexer = Substitute.For<ITunerStreamMultiplexer>();
        var processFactory = Substitute.For<IMediaProcessFactory>();
        processFactory.Start(Arg.Any<MediaProcessRequest>()).Returns(call =>
        {
            var request = call.Arg<MediaProcessRequest>();
            var lateTracks = request.Arguments.Contains("1000000") ? delayedTracks : "";
            var metadata = $$$"""{"streams":[{{{primaryTracks}}}{{{lateTracks}}}],"frames":[{{{captionFrame}}}],"format":{"format_name":"mpegts"}}""";
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Lineup.TestSupport.FakeFFmpeg", configuration, "Lineup.TestSupport.FakeFFmpeg.dll"));
            return Process.Start(new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { executable, "probe-json", metadata }
            }) ?? throw new InvalidOperationException("Unable to start deterministic FFprobe.");
        });
        var service = new MediaProbeService(NullLogger<MediaProbeService>.Instance, multiplexer, processFactory, graph);
        try
        {
            await using var viewer = await graph.AcquireAsync(descriptor, open, token);

            // Act
            var first = await service.ProbeAsync(descriptor, open, "synthetic-source", hints, token);
            var second = await service.ProbeAsync(descriptor, open, "synthetic-source", hints, token);

            // Assert
            Assert.Collection(first.Tracks.Where(track => track.Type == MediaTrackType.Audio),
                track => Assert.Equal(0x32, track.TransportStreamId),
                track => Assert.Equal(0x33, track.TransportStreamId));
            Assert.Contains(first.Tracks, track => track is { Type: MediaTrackType.Subtitle, TransportStreamId: 0x34 });
            Assert.Contains(first.Tracks, track => track.IsEmbeddedClosedCaptions);
            Assert.Equal(first.Tracks, second.Tracks);
            processFactory.Received(1).Start(Arg.Any<MediaProcessRequest>());
        }
        finally
        {
            await graph.StopAsync(CancellationToken.None);
            await pipe.Writer.CompleteAsync();
        }
    }

    private const string VideoJson = """{"streams":[{"index":0,"codec_type":"video","codec_name":"h264","width":1280,"height":720}]}""";
    private const string AudioJson = """{"streams":[{"index":0,"codec_type":"video","codec_name":"h264"},{"index":1,"codec_type":"audio","codec_name":"ac4","channels":6,"sample_rate":"48000"}]}""";

    private static StreamAcquisitionDescriptor Descriptor()
    {
        var device = PhysicalDeviceId.New();
        return new StreamAcquisitionDescriptor(device, new PhysicalAcquisitionKey(new SourceChannelId(device, "140.1"), "none"), new PhysicalTunerCapacity(1));
    }

    private static ValueTask<IStreamSourceLease> UnusedAcquisition(CancellationToken cancellationToken) => throw new InvalidOperationException("The deterministic multiplexer owns test input.");

    private static MediaProbeService CreateService(Func<string> nextMetadata)
    {
        var multiplexer = Substitute.For<ITunerStreamMultiplexer>();
        multiplexer.SubscribeAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<CancellationToken>()).Returns(_ => new MemoryStream());
        return new MediaProbeService(NullLogger<MediaProbeService>.Instance, multiplexer, (_, _, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(MediaProbeParser.Parse(nextMetadata()));
        });
    }
}
