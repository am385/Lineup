using Lineup.Core.Common.Streaming;
using Lineup.Core.Streaming;
using NSubstitute;
using Xunit;

namespace Lineup.Core.VirtualOutputs.Runtime.Tests;

/// <summary>Verifies atomic active-stream presentation updates.</summary>
public sealed class ActiveStreamRegistryTests
{
    /// <summary>Verifies raw, normalized and final rates follow their own producer nodes without replacing reported metadata or multiplying shared viewers.</summary>
    [Theory]
    [InlineData("acquisition")]
    [InlineData("composition")]
    public void GetActiveStreams_ProjectsExactProducerStageRates(string sourceKind)
    {
        // Arrange
        var graph = Substitute.For<IStreamingSessionGraph>();
        graph.GetDiagnostics().Returns(new StreamingSessionGraphDiagnostics(
        [
            new(sourceKind, "raw", 1, true) { NodeId = "raw", BitRates = Rate(10_000_000, 9_000_000) },
            new("transform", "physical", 1, true) { NodeId = "physical", ParentNodeId = "raw", Stage = "source-normalization", BitRates = Rate(6_000_000, 5_000_000) },
            new("transform", "virtual", 2, true) { NodeId = "virtual", ParentNodeId = "physical", Stage = "virtual-mpegts", BitRates = Rate(3_000_000, 2_000_000) }
        ], []));
        var registry = new ActiveStreamRegistry(streamingGraph: graph);
        var media = new ActiveStreamMediaSnapshot(20_000_000,
            [new(0, MediaTrackType.Video, "h264", 19_000_000, 1920, 1080, null, null) { BitRateStreamId = 0x100 }]);
        var stream = new ActiveStreamSnapshot("one", "1", HostedStreamFormat.MpegTs, DateTime.UtcNow, media.BitRate, [])
        {
            Flow = new() { ProducerNodeId = "virtual" },
            PhysicalInput = media,
            PhysicalOutput = media,
            VirtualOutput = media
        };
        registry.Register(stream);
        registry.Register(stream with { SessionId = "two" });

        // Act
        var snapshots = registry.GetActiveStreams();

        // Assert
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, snapshot =>
        {
            Assert.Equal(10_000_000, snapshot.PhysicalInput!.MeasuredRate!.BitsPerSecond);
            Assert.Equal(6_000_000, snapshot.PhysicalOutput!.MeasuredRate!.BitsPerSecond);
            Assert.Equal(3_000_000, snapshot.VirtualOutput!.MeasuredRate!.BitsPerSecond);
            Assert.Equal(9_000_000, snapshot.PhysicalInput.Tracks[0].MeasuredBitRate);
            Assert.Equal(5_000_000, snapshot.PhysicalOutput.Tracks[0].MeasuredBitRate);
            Assert.Equal(2_000_000, snapshot.VirtualOutput.Tracks[0].MeasuredBitRate);
            Assert.Equal(19_000_000, snapshot.PhysicalInput.Tracks[0].BitRate);
            Assert.Equal(20_000_000, snapshot.SourceBitRate);
        });

        static StreamBitRateSnapshot Rate(long total, long payload) => new(total, 1_000, new Dictionary<int, long> { [0x100] = payload });
    }

    /// <summary>Verifies output samplers survive metadata refreshes but are not read after their viewer is removed.</summary>
    [Fact]
    public void SetOutputBitRateSource_UsesRepresentationIdentityAndStopsWithViewer()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();
        var media = new ActiveStreamMediaSnapshot(null,
        [
            new(0, MediaTrackType.Video, "h264", null, 1920, 1080, null, null) { BitRateStreamId = 0 },
            new(0, MediaTrackType.Video, "h264", 5_000_000, 1280, 720, null, null) { BitRateStreamId = 1, BitRateIsTarget = true }
        ]);
        var stream = new ActiveStreamSnapshot("one", "1", HostedStreamFormat.Cmaf, DateTime.UtcNow, null, []) { VirtualOutput = media };
        registry.Register(stream);
        var reads = 0;
        registry.SetOutputBitRateSource("one", () =>
        {
            reads++;
            return new(8_000_000, null, new Dictionary<int, long> { [0] = 4_000_000, [1] = 3_000_000 });
        });
        registry.Register(stream);
        registry.TryUpdate("one", current => current with { ClientId = "viewer" });

        // Act
        var measured = Assert.Single(registry.GetActiveStreams());
        registry.Unregister("one");
        var empty = registry.GetActiveStreams();

        // Assert
        Assert.Equal(8_000_000, measured.VirtualOutput!.MeasuredRate!.BitsPerSecond);
        Assert.Equal(4_000_000, measured.VirtualOutput.Tracks[0].MeasuredBitRate);
        Assert.Equal(3_000_000, measured.VirtualOutput.Tracks[1].MeasuredBitRate);
        Assert.Equal(5_000_000, measured.VirtualOutput.Tracks[1].BitRate);
        Assert.Equal(1, reads);
        Assert.Empty(empty);
    }

    /// <summary>Verifies mutable deserialized worker measurement dictionaries cannot change a registered snapshot afterward.</summary>
    [Fact]
    public void Register_WorkerMeasurements_RetainsIndependentSnapshot()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();
        var payloads = new Dictionary<int, long> { [0] = 100_000 };
        var media = new ActiveStreamMediaSnapshot(null, []) { MeasuredRate = new(110_000, null, payloads) };
        var stream = new ActiveStreamSnapshot("one", "1", HostedStreamFormat.Cmaf, DateTime.UtcNow, null, []) { VirtualOutput = media };

        // Act
        registry.Register(stream);
        payloads[0] = 999_000;
        var retained = Assert.Single(registry.GetActiveStreams());

        // Assert
        Assert.Equal(100_000, retained.VirtualOutput!.MeasuredRate!.Tracks[0]);
    }

    /// <summary>Verifies pending reservations atomically occupy active-stream capacity and cannot be bypassed by direct registration.</summary>
    [Fact]
    public void TryBeginStartup_PendingReservation_PreventsOversubscription()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();
        using var startup = registry.TryBeginStartup(1, () => { });
        var stream = new ActiveStreamSnapshot("one", "1", HostedStreamFormat.Cmaf, DateTime.UtcNow, null, []);

        // Act
        var rejected = registry.TryBeginStartup(1, () => { });
        var bypass = registry.TryRegister(stream with { SessionId = "bypass" }, 1, () => { });
        var accepted = startup!.TryRegister(stream, () => { });
        startup.Dispose();

        // Assert
        Assert.Null(rejected);
        Assert.False(bypass);
        Assert.True(accepted);
        Assert.Equal("one", Assert.Single(registry.GetActiveStreams()).SessionId);
        Assert.Null(registry.TryBeginStartup(1, () => { }));
    }

    /// <summary>Verifies a registered but not-yet-ready producer still consumes a startup slot and completion releases only that slot.</summary>
    [Fact]
    public void TryBeginStartup_StartupLimit_IsIndependentOfActiveViewerLimit()
    {
        // Arrange
        var registry = new ActiveStreamRegistry(resources: new() { MaximumPendingStarts = 1 });
        using var startup = registry.TryBeginStartup(0, () => { });
        var stream = new ActiveStreamSnapshot("one", "1", HostedStreamFormat.Cmaf, DateTime.UtcNow, null, []);
        Assert.True(startup!.TryRegister(stream, () => { }));

        // Act
        var rejected = registry.TryBeginStartup(0, () => { });
        registry.CompleteStartup("one");
        using var next = registry.TryBeginStartup(0, () => { });

        // Assert
        Assert.Null(rejected);
        Assert.NotNull(next);
        Assert.Single(registry.GetActiveStreams());
    }

    /// <summary>Verifies failed or canceled startup cleanup is idempotent and restores both reservations.</summary>
    [Fact]
    public void Dispose_PendingStartup_ReleasesReservation()
    {
        // Arrange
        var registry = new ActiveStreamRegistry(resources: new() { MaximumPendingStarts = 1 });
        var startup = registry.TryBeginStartup(1, () => { });

        // Act
        startup!.Dispose();
        startup.Dispose();
        using var next = registry.TryBeginStartup(1, () => { });

        // Assert
        Assert.NotNull(next);
        Assert.False(startup.TryRegister(new("stale", "1", HostedStreamFormat.Cmaf, DateTime.UtcNow, null, []), () => { }));
        Assert.Empty(registry.GetActiveStreams());
    }

    /// <summary>Verifies simultaneous startups cannot race past the agreed host budget.</summary>
    [Fact]
    public void TryBeginStartup_ConcurrentCalls_EnforcesExactLimit()
    {
        // Arrange
        var registry = new ActiveStreamRegistry(resources: new() { MaximumPendingStarts = 8 });
        var leases = new System.Collections.Concurrent.ConcurrentBag<IStreamStartupLease>();

        // Act
        Parallel.For(0, 64, _ =>
        {
            if (registry.TryBeginStartup(0, () => { }) is { } lease)
            {
                leases.Add(lease);
            }
        });

        // Assert
        Assert.Equal(8, leases.Count);
        foreach (var lease in leases)
        {
            lease.Dispose();
        }
        using var recovered = registry.TryBeginStartup(0, () => { });
        Assert.NotNull(recovered);
    }

    /// <summary>Verifies shutdown requests cancellation and waits for pending startup ownership to be released.</summary>
    [Fact]
    public async Task StopAllAsync_PendingStartup_StopsAndDrainsReservation()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();
        IStreamStartupLease? startup = null;
        var stopped = false;
        startup = registry.TryBeginStartup(0, () => { stopped = true; startup!.Dispose(); });

        // Act
        await registry.StopAllAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(stopped);
        Assert.Null(registry.TryBeginStartup(0, () => { }));
    }

    /// <summary>Verifies updates replace presentation metadata while preserving the registered stop callback.</summary>
    [Fact]
    public void TryUpdate_ExistingStream_PreservesStopCallback()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();
        var stopRequested = false;
        registry.Register(
            new ActiveStreamSnapshot("stream", "48.3", HostedStreamFormat.MpegTs, DateTime.UtcNow, null, []),
            () => stopRequested = true);

        // Act
        var updated = registry.TryUpdate("stream", current => current with
        {
            Format = HostedStreamFormat.Cmaf,
            WorkerMediaSessionId = "worker-media"
        });
        var stopped = registry.RequestStop("stream");

        // Assert
        Assert.True(updated);
        Assert.True(stopped);
        Assert.True(stopRequested);
        var snapshot = Assert.Single(registry.GetActiveStreams());
        Assert.Equal(HostedStreamFormat.Cmaf, snapshot.Format);
        Assert.Equal("worker-media", snapshot.WorkerMediaSessionId);
    }

    /// <summary>Verifies stale worker reports cannot recreate an active stream that has already ended.</summary>
    [Fact]
    public void TryUpdate_MissingStream_DoesNotCreateStream()
    {
        // Arrange
        var registry = new ActiveStreamRegistry();

        // Act
        var updated = registry.TryUpdate(
            "missing",
            current => current with { WorkerMediaSessionId = "worker-media" });

        // Assert
        Assert.False(updated);
        Assert.Empty(registry.GetActiveStreams());
    }
}
