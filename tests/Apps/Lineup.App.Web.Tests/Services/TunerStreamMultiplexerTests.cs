using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies the Web transport adapter preserves Core graph ownership and effective-source behavior.</summary>
public sealed class TunerStreamMultiplexerTests
{
    /// <summary>Verifies each shared stage repairs only AC-4 still copied at that stage, and includes its mapping in producer identity.</summary>
    [Theory]
    [InlineData(OutputAudioPolicy.Copy)]
    [InlineData(OutputAudioPolicy.Ac3)]
    public async Task Ac4Copy_PhysicalAndVirtualStages_UseEffectiveTrackIdentity(OutputAudioPolicy physicalAudio)
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var lease = Substitute.For<IStreamSessionLease>();
        lease.Stream.Returns(new MemoryStream());
        IReadOnlyList<StreamTransformStage>? stages = null;
        graph.AcquirePipelineAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(),
            Arg.Do<IReadOnlyList<StreamTransformStage>>(value => stages = value), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(lease);
        var source = new MediaProbeResult(
        [
            new(3, MediaTrackType.Video, "hevc", null, 1920, 1080, null, null),
            new(7, MediaTrackType.Audio, "ac4", null, null, null, 12, 46_034)
        ], null);
        var multiplexer = CreateMultiplexer(graph);

        // Act
        await using var stream = await multiplexer.SubscribeMpegTsAsync(CreateDescriptor(), _ => throw new InvalidOperationException(), "source", source,
            new() { AlwaysTranscodeVideo = true, Ac4Audio = physicalAudio }, new() { Ac4Audio = OutputAudioPolicy.Copy },
            new(), TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(stages);
        Assert.Equal(["source-normalization", "virtual-mpegts"], stages.Select(stage => stage.Key.Stage));
        foreach (var stage in stages)
        {
            using var identity = JsonDocument.Parse(stage.Key.SettingsKey);
            var pids = identity.RootElement.GetProperty("Ac4PacketIds").EnumerateArray().Select(value => value.GetInt32()).ToArray();
            Assert.Equal(physicalAudio == OutputAudioPolicy.Copy ? [257] : Array.Empty<int>(), pids);
        }
    }

    /// <summary>Verifies subscriptions delegate acquisition identity and ownership to the Core graph.</summary>
    [Fact]
    public async Task SubscribeAsync_Descriptor_UsesGraphAndDisposesLease()
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var lease = Substitute.For<IStreamSessionLease>();
        lease.Stream.Returns(new MemoryStream([1, 2, 3]));
        lease.ProducerNodeId.Returns("producer-node");
        graph.AcquireAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        var multiplexer = CreateMultiplexer(graph);
        var descriptor = CreateDescriptor();
        StreamAcquisitionFactory factory = _ => throw new InvalidOperationException();

        // Act
        string producerNodeId;
        await using (var stream = await multiplexer.SubscribeAsync(descriptor, factory, TestContext.Current.CancellationToken))
        {
            Assert.Equal(1, stream.ReadByte());
            producerNodeId = Assert.IsAssignableFrom<IStreamProducerCorrelation>(stream).ProducerNodeId;
        }

        // Assert
        await graph.Received(1).AcquireAsync(descriptor, factory, Arg.Any<CancellationToken>());
        await lease.Received(1).DisposeAsync();
        Assert.Equal("producer-node", producerNodeId);
    }

    /// <summary>Verifies progressive effective sources use the unmodified shared acquisition.</summary>
    [Fact]
    public async Task SubscribeEffectiveAsync_ProgressiveSource_UsesRawGraphAcquisition()
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var lease = Substitute.For<IStreamSessionLease>();
        lease.Stream.Returns(new MemoryStream());
        graph.AcquireAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        var multiplexer = CreateMultiplexer(graph);
        var source = new MediaProbeResult(
            [new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1920, 1080, null, null) { ScanType = VideoScanType.Progressive }],
            null);
        var profile = new PhysicalTranscodeProfile();

        // Act
        await using var stream = await multiplexer.SubscribeEffectiveAsync(
            CreateDescriptor(),
            _ => throw new InvalidOperationException(),
            "source",
            source,
            profile,
            new LineupSettings(),
            TestContext.Current.CancellationToken);

        // Assert
        await graph.Received(1).AcquireAsync(
            Arg.Any<StreamAcquisitionDescriptor>(),
            Arg.Any<StreamAcquisitionFactory>(),
            Arg.Any<CancellationToken>());
        await graph.DidNotReceive().AcquireTransformAsync(
            Arg.Any<StreamAcquisitionDescriptor>(),
            Arg.Any<StreamTransformKey>(),
            Arg.Any<StreamAcquisitionFactory>(),
            Arg.Any<IStreamTransform>(),
            Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies startup input uses the exact selected acquisition regardless of provider and releases unused reservations.</summary>
    [Theory]
    [InlineData("hdhomerun")]
    [InlineData("lineup-link")]
    [InlineData("other-provider")]
    public async Task ReserveStartupInputAsync_UsesExactAcquisitionRegardlessOfProvider(string adapterKind)
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var lease = Substitute.For<IStreamSessionLease>();
        var descriptor = CreateDescriptor() with { AdapterKind = adapterKind };
        var device = Substitute.For<IPhysicalTunerDevice>();
        device.Snapshot.Returns(new PhysicalDeviceSnapshot { Id = descriptor.DeviceId, Kind = adapterKind, Name = "Source", Capacity = descriptor.Capacity });
        var candidate = new ResolvedStreamingCandidate
        {
            PhysicalDevice = device,
            SourceChannelId = descriptor.AcquisitionKey.ChannelId,
            Acquisition = descriptor,
            DiagnosticUri = new("http://source.example/stream"),
            PhysicalProfile = new()
        };
        graph.AcquirePipelineAsync(descriptor, Arg.Any<StreamAcquisitionFactory>(), Arg.Any<IReadOnlyList<StreamTransformStage>>(),
            TimeSpan.Zero, Arg.Any<CancellationToken>(), true).Returns(lease);
        var multiplexer = CreateMultiplexer(graph);
        var token = TestContext.Current.CancellationToken;

        // Act
        var reserved = await multiplexer.ReserveStartupInputAsync(candidate, TimeSpan.FromSeconds(6), token);
        await reserved.DisposeAsync();

        // Assert
        await graph.Received(1).AcquirePipelineAsync(descriptor, candidate.OpenAsync,
            Arg.Is<IReadOnlyList<StreamTransformStage>>(steps => steps.Count == 0), TimeSpan.Zero, token, true);
        await lease.Received(1).DisposeAsync();
    }

    /// <summary>Verifies hosted processing inputs request bounded startup protection for both raw and normalized sources.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubscribeEffectiveAsync_ProcessingInput_UsesProtectedPipeline(bool normalize)
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var lease = Substitute.For<IStreamSessionLease>();
        lease.Stream.Returns(new MemoryStream([0x47, 1, 2, 3]));
        IReadOnlyList<StreamTransformStage>? stages = null;
        graph.AcquirePipelineAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(),
            Arg.Do<IReadOnlyList<StreamTransformStage>>(value => stages = value), TimeSpan.Zero, Arg.Any<CancellationToken>(), true).Returns(lease);
        var multiplexer = CreateMultiplexer(graph);
        var source = new MediaProbeResult(
            [new MediaTrackMetadata(0, MediaTrackType.Video, "mpeg2video", null, 1920, 1080, null, null) { ScanType = VideoScanType.Interlaced }], null);
        var profile = new PhysicalTranscodeProfile { Deinterlace = normalize ? SourceDeinterlacePolicy.SourceFrameRate : SourceDeinterlacePolicy.Preserve };
        var descriptor = CreateDescriptor();
        StreamAcquisitionFactory factory = _ => throw new InvalidOperationException();

        // Act
        await using (var stream = await multiplexer.SubscribeEffectiveAsync(descriptor, factory, "source", source, profile, new(),
                         TestContext.Current.CancellationToken, processingInput: true))
        {
            Assert.Equal(0x47, stream.ReadByte());
        }

        // Assert
        Assert.NotNull(stages);
        Assert.Equal(normalize ? ["source-normalization"] : Array.Empty<string>(), stages.Select(stage => stage.Key.Stage));
        await graph.Received(1).AcquirePipelineAsync(descriptor, factory, Arg.Any<IReadOnlyList<StreamTransformStage>>(), TimeSpan.Zero, Arg.Any<CancellationToken>(), true);
        await lease.Received(1).DisposeAsync();
    }

    /// <summary>Verifies effective metadata reflects requested physical normalization.</summary>
    [Fact]
    public void GetEffectiveSource_InterlacedNormalization_ReturnsProgressiveH264()
    {
        // Arrange
        var multiplexer = CreateMultiplexer(Substitute.For<IStreamingSessionGraph>());
        var source = new MediaProbeResult(
            [new MediaTrackMetadata(0, MediaTrackType.Video, "mpeg2video", null, 1920, 1080, null, null) { ScanType = VideoScanType.Interlaced }],
            null);
        var profile = new PhysicalTranscodeProfile { Deinterlace = SourceDeinterlacePolicy.SourceFrameRate };

        // Act
        var effective = multiplexer.GetEffectiveSource(source, profile);

        // Assert
        var video = Assert.Single(effective.Tracks);
        Assert.Equal(VideoScanType.Progressive, video.ScanType);
        Assert.Equal("h264", video.Codec);
    }

    /// <summary>Verifies MPEG-TS subscriptions build one ordered graph pipeline and pass the configured warm period.</summary>
    [Fact]
    public async Task SubscribeMpegTsAsync_PhysicalAndVirtualTransforms_UsesOrderedPipeline()
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var lease = Substitute.For<IStreamSessionLease>();
        lease.Stream.Returns(new MemoryStream());
        IReadOnlyList<StreamTransformStage>? capturedStages = null;
        graph.AcquirePipelineAsync(
                Arg.Any<StreamAcquisitionDescriptor>(),
                Arg.Any<StreamAcquisitionFactory>(),
                Arg.Do<IReadOnlyList<StreamTransformStage>>(stages => capturedStages = stages),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>())
            .Returns(lease);
        var multiplexer = CreateMultiplexer(graph);
        var source = new MediaProbeResult(
        [
            new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1920, 1080, null, null) { ScanType = VideoScanType.Progressive },
            new MediaTrackMetadata(1, MediaTrackType.Audio, "ac4", null, null, null, 6, 48_000)
        ], null);
        var physicalProfile = new PhysicalTranscodeProfile { Ac4Audio = OutputAudioPolicy.Ac3 };
        var keepWarm = TimeSpan.FromSeconds(15);

        // Act
        await using var stream = await multiplexer.SubscribeMpegTsAsync(
            CreateDescriptor(),
            _ => throw new InvalidOperationException(),
            "source",
            source,
            physicalProfile,
            new VirtualTranscodeProfile { Ac4Audio = OutputAudioPolicy.Ac3 },
            new LineupSettings(),
            keepWarm,
            TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(capturedStages);
        Assert.Equal(["source-normalization", "virtual-mpegts"], capturedStages.Select(stage => stage.Key.Stage));
        await graph.Received(1).AcquirePipelineAsync(
            Arg.Any<StreamAcquisitionDescriptor>(),
            Arg.Any<StreamAcquisitionFactory>(),
            Arg.Any<IReadOnlyList<StreamTransformStage>>(),
            keepWarm,
            Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies host shutdown delegates ordered graph cleanup.</summary>
    [Fact]
    public async Task StopAsync_DelegatesToGraph()
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        var multiplexer = CreateMultiplexer(graph);

        // Act
        await multiplexer.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        await graph.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies acquisition failures propagate without manufacturing a transport stream.</summary>
    [Fact]
    public async Task SubscribeAsync_GraphFailure_Propagates()
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        graph.AcquireAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IStreamSessionLease>(new IOException("source failed")));
        var multiplexer = CreateMultiplexer(graph);

        // Act
        var operation = multiplexer.SubscribeAsync(
            CreateDescriptor(),
            _ => throw new InvalidOperationException(),
            TestContext.Current.CancellationToken).AsTask();

        // Assert
        await Assert.ThrowsAsync<IOException>(() => operation);
    }

    /// <summary>Verifies progressive effective metadata is preserved without allocation or rewriting.</summary>
    [Fact]
    public void GetEffectiveSource_ProgressiveInput_ReturnsOriginalMetadata()
    {
        // Arrange
        var multiplexer = CreateMultiplexer(Substitute.For<IStreamingSessionGraph>());
        var source = new MediaProbeResult(
            [new MediaTrackMetadata(0, MediaTrackType.Video, "h264", 2_000_000, 1280, 720, null, null) { ScanType = VideoScanType.Progressive }],
            2_000_000);

        // Act
        var effective = multiplexer.GetEffectiveSource(source, new PhysicalTranscodeProfile());

        // Assert
        Assert.Same(source, effective);
    }

    private static TunerStreamMultiplexer CreateMultiplexer(IStreamingSessionGraph graph) =>
        new(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance);

    private static StreamAcquisitionDescriptor CreateDescriptor()
    {
        var deviceId = PhysicalDeviceId.New();
        return new StreamAcquisitionDescriptor(
            deviceId,
            new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "7.1"), "none"),
            new PhysicalTunerCapacity(1));
    }
}
