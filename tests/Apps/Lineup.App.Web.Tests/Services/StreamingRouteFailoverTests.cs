using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Lineup.Plugin.LineupLink.Physical;
using Lineup.Plugin.LineupLink.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies ordered physical failover routing.</summary>
public sealed class StreamingRouteFailoverTests
{
    /// <summary>Verifies two stalled preferred sources leave a deterministic fair share for a healthy third source within the overall budget.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_TwoStalledCandidates_LeavesTimeForHealthySource()
    {
        // Arrange
        var clock = new AcquisitionClock();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = StalledDevice(firstStarted);
        var second = StalledDevice(secondStarted);
        var healthy = new FakeDevice(PhysicalDeviceId.New(), false, streamFactory: () => new BlockingStream());
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        var route = Route(new[] { first, second, healthy }.Select(device => Candidate(device, new SourceChannelId(device.Snapshot.Id, "1"), "http://source.invalid/1")).ToArray());
        var opening = multiplexer.SubscribeFirstAvailableAsync(route, TestContext.Current.CancellationToken).AsTask();
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            // Act
            clock.Advance(TimeSpan.FromSeconds(7));
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(7));
            await using var selected = await opening.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            // Assert
            Assert.Same(healthy, selected.Candidate.PhysicalDevice);
            Assert.Equal(TimeSpan.FromSeconds(14), clock.GetElapsedTime(0));
            Assert.Equal(0, clock.ActiveTimerCount);
            Assert.Single(healthy.Requests);
        }
        finally
        {
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies the overall deadline prevents any later physical candidate from starting after the acquisition allowance expires.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_OverallBudgetExhausted_DoesNotStartLaterSource()
    {
        // Arrange
        var clock = new AcquisitionClock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = StalledDevice(started);
        var healthy = new FakeDevice(PhysicalDeviceId.New(), false);
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        var opening = multiplexer.SubscribeFirstAvailableAsync(Route(
            [Candidate(stalled, new SourceChannelId(stalled.Snapshot.Id, "1"), "http://source.invalid/1"),
             Candidate(healthy, new SourceChannelId(healthy.Snapshot.Id, "1"), "http://source.invalid/1")]), TestContext.Current.CancellationToken).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        try
        {
            // Act
            clock.Advance(TimeSpan.FromSeconds(20));
            var failure = await Record.ExceptionAsync(() => opening.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

            // Assert
            var acquisition = Assert.IsType<StreamAcquisitionException>(failure);
            Assert.Contains(acquisition.CandidateFailures, candidate => candidate.Code == "source_acquisition_timeout");
            Assert.Empty(healthy.Requests);
            Assert.Equal(0, clock.ActiveTimerCount);
            Assert.Empty(graph.GetDiagnostics().Nodes);
        }
        finally
        {
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private static IPhysicalTunerDevice StalledDevice(TaskCompletionSource started)
    {
        var device = Substitute.For<IPhysicalTunerDevice>();
        device.Snapshot.Returns(new PhysicalDeviceSnapshot { Id = PhysicalDeviceId.New(), Kind = "stalled", Name = "Stalled", Capacity = new PhysicalTunerCapacity(1) });
        device.OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>()).Returns(call => WaitAsync(call.Arg<CancellationToken>()));
        return device;

        async ValueTask<IPhysicalStreamLease> WaitAsync(CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new IOException("The controlled source should have been canceled.");
        }
    }

    /// <summary>Verifies invalid live responses do not bypass healthy-source failover or structured route failures.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubscribeFirstAvailableAsync_InvalidStreamResponse_IsolatesCandidate(bool hasFallback)
    {
        // Arrange
        await using var remote = new RejectedLinkSource(HttpStatusCode.OK);
        using var device = Assert.IsType<LineupLinkPhysicalTunerDevice>(await remote.CreateDeviceAsync());
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken)).Id;
        var healthy = new FakeDevice(PhysicalDeviceId.New(), fail: false);
        var candidates = new List<ResolvedStreamingCandidate> { Candidate(device, channel, remote.BaseUri.ToString()) };
        if (hasFallback)
        {
            candidates.Add(Candidate(healthy, new SourceChannelId(healthy.Snapshot.Id, "healthy"), "http://local/source"));
        }
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance);

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var selected = await multiplexer.SubscribeFirstAvailableAsync(Route(candidates), TestContext.Current.CancellationToken);
            Assert.Same(healthy, selected.Candidate.PhysicalDevice);
        });

        // Assert
        if (hasFallback)
        {
            Assert.Null(failure);
            Assert.Single(healthy.Requests);
        }
        else
        {
            var aggregate = Assert.IsType<StreamAcquisitionException>(failure);
            var candidate = Assert.Single(aggregate.CandidateFailures);
            Assert.Equal(channel, candidate.ChannelId);
            Assert.Equal(PhysicalStreamFailureCategory.Error, candidate.Category);
            Assert.Equal("source_error", candidate.Code);
            Assert.DoesNotContain("test-token", candidate.Message, StringComparison.Ordinal);
            Assert.IsType<InvalidDataException>(Assert.Single(Assert.IsType<AggregateException>(aggregate.InnerException).InnerExceptions));
        }
        Assert.Empty(capacity.GetDiagnostics());
        Assert.Empty(graph.GetDiagnostics().Nodes);
    }

    /// <summary>Verifies a sole remote source can finish discovery after ten seconds within the configured overall allowance.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_SoleSourceDiscovery_UsesRemainingOverallAllowance()
    {
        // Arrange
        var clock = new AcquisitionClock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = Substitute.For<IPhysicalTunerDevice>();
        device.Snapshot.Returns(new PhysicalDeviceSnapshot { Id = PhysicalDeviceId.New(), Kind = "delayed", Name = "Delayed source", Capacity = new PhysicalTunerCapacity(1) });
        device.OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>()).Returns(call => OpenAsync(call.Arg<CancellationToken>()));
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        var pending = multiplexer.SubscribeFirstAvailableAsync(Route(
            [Candidate(device, new SourceChannelId(device.Snapshot.Id, "1"), "http://source.invalid/1")]), TestContext.Current.CancellationToken).AsTask();
        try
        {
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);

            // Act
            clock.Advance(TimeSpan.FromMilliseconds(10100));
            ready.TrySetResult();
            await using var selected = await pending.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            // Assert
            Assert.Same(device, selected.Candidate.PhysicalDevice);
            Assert.Equal(0, clock.ActiveTimerCount);
        }
        finally
        {
            ready.TrySetResult();
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }

        async ValueTask<IPhysicalStreamLease> OpenAsync(CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await ready.Task.WaitAsync(cancellationToken);
            return new FakeLease(new BlockingStream());
        }
    }

    /// <summary>Verifies stream headers and error bodies share a bounded per-candidate acquisition phase.</summary>
    [Theory]
    [InlineData("headers", true)]
    [InlineData("error-body", true)]
    [InlineData("headers", false)]
    [InlineData("error-body", false)]
    public async Task SubscribeFirstAvailableAsync_StalledStream_UsesCandidateBudget(string stalledPhase, bool hasFallback)
    {
        // Arrange
        await using var remote = new RejectedLinkSource(HttpStatusCode.ServiceUnavailable) { StalledStreamPhase = stalledPhase };
        using var device = Assert.IsType<LineupLinkPhysicalTunerDevice>(await remote.CreateDeviceAsync());
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken)).Id;
        var healthy = new FakeDevice(PhysicalDeviceId.New(), fail: false, streamFactory: () => new BlockingStream());
        var clock = new AcquisitionClock();
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        var candidates = new List<ResolvedStreamingCandidate> { Candidate(device, channel, remote.BaseUri.ToString()) };
        if (hasFallback)
        {
            candidates.Add(Candidate(healthy, new SourceChannelId(healthy.Snapshot.Id, "healthy"), "http://local/source"));
        }
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var operation = multiplexer.SubscribeFirstAvailableAsync(Route(candidates), caller.Token).AsTask();
        try
        {
            await remote.StreamStalled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            // Act
            clock.Advance(TimeSpan.FromSeconds(hasFallback ? 9 : 19));
            Assert.False(operation.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));

            // Assert
            if (hasFallback)
            {
                await using var selected = await operation.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
                clock.Advance(TimeSpan.FromMinutes(5));
                Assert.Same(healthy, selected.Candidate.PhysicalDevice);
                Assert.Single(healthy.Requests);
                Assert.Equal(healthy.Snapshot.Id, Assert.Single(capacity.GetDiagnostics()).DeviceId);
            }
            else
            {
                var exception = await Assert.ThrowsAsync<StreamAcquisitionException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
                var failure = Assert.Single(exception.CandidateFailures);
                Assert.Equal(channel, failure.ChannelId);
                Assert.Equal(PhysicalStreamFailureCategory.Unavailable, failure.Category);
                Assert.Equal("source_acquisition_timeout", failure.Code);
                Assert.True(failure.Retryable);
                Assert.IsType<TimeoutException>(Assert.Single(Assert.IsType<AggregateException>(exception.InnerException).InnerExceptions));
                Assert.Empty(healthy.Requests);
            }
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(0, clock.ActiveTimerCount);
            Assert.Empty(capacity.GetDiagnostics());
            Assert.Empty(graph.GetDiagnostics().Nodes);
        }
        finally
        {
            await caller.CancelAsync();
            await Record.ExceptionAsync(() => operation);
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies explicit caller cancellation takes precedence over a simultaneous candidate deadline and never opens fallback.</summary>
    [Theory]
    [InlineData("headers")]
    [InlineData("error-body")]
    public async Task SubscribeFirstAvailableAsync_CallerCancels_DoesNotAttemptFallback(string stalledPhase)
    {
        // Arrange
        await using var remote = new RejectedLinkSource(HttpStatusCode.ServiceUnavailable) { StalledStreamPhase = stalledPhase };
        using var device = Assert.IsType<LineupLinkPhysicalTunerDevice>(await remote.CreateDeviceAsync());
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken)).Id;
        var healthy = new FakeDevice(PhysicalDeviceId.New(), fail: false);
        var clock = new AcquisitionClock();
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var operation = multiplexer.SubscribeFirstAvailableAsync(Route(
            [Candidate(device, channel, remote.BaseUri.ToString()), Candidate(healthy, new SourceChannelId(healthy.Snapshot.Id, "healthy"), "http://local/source")]), caller.Token).AsTask();
        await remote.StreamStalled.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        // Act
        await caller.CancelAsync();
        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        // Assert
        Assert.Empty(healthy.Requests);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Empty(capacity.GetDiagnostics());
        Assert.Empty(graph.GetDiagnostics().Nodes);
    }

    /// <summary>Verifies an established remote body outlives candidate startup deadlines and remains readable until viewer cancellation.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_LiveBody_OutlivesAcquisitionDeadline()
    {
        // Arrange
        await using var remote = new RejectedLinkSource(HttpStatusCode.OK) { LiveStream = true };
        using var device = Assert.IsType<LineupLinkPhysicalTunerDevice>(await remote.CreateDeviceAsync());
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken)).Id;
        var clock = new AcquisitionClock();
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var selected = await multiplexer.SubscribeFirstAvailableAsync(Route([Candidate(device, channel, remote.BaseUri.ToString())]), caller.Token);
        var packet = new byte[1];
        await selected.Stream.ReadExactlyAsync(packet, caller.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0x47, packet[0]);

        // Act
        clock.Advance(TimeSpan.FromMinutes(5));
        remote.ContinueStream.TrySetResult();
        await selected.Stream.ReadExactlyAsync(packet, caller.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var pendingRead = selected.Stream.ReadAsync(new byte[1], caller.Token).AsTask();
        await caller.CancelAsync();

        // Assert
        Assert.Equal(0x48, packet[0]);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Equal(1, remote.StreamRequestCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingRead.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await selected.DisposeAsync();
        Assert.Empty(capacity.GetDiagnostics());
        Assert.Empty(graph.GetDiagnostics().Nodes);
    }

    /// <summary>Verifies a timing-out subscriber does not cancel the same pending acquisition still owned by another subscriber.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_SharedPendingAcquisition_TimeoutReleasesOnlyOneSubscriber()
    {
        // Arrange
        var physical = Substitute.For<IPhysicalTunerDevice>();
        physical.Snapshot.Returns(new PhysicalDeviceSnapshot
        {
            Id = PhysicalDeviceId.New(),
            Name = "Pending source",
            Kind = "fake",
            Capacity = new PhysicalTunerCapacity(1)
        });
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sourceLifetime = default;
        physical.OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>()).Returns(call => OpenAsync(call.Arg<CancellationToken>()));
        var healthy = new FakeDevice(PhysicalDeviceId.New(), fail: false, streamFactory: () => new BlockingStream());
        var candidate = Candidate(physical, new SourceChannelId(physical.Snapshot.Id, "station"), "http://pending/source");
        var clock = new AcquisitionClock();
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var firstMux = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, clock);
        var secondMux = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance, new AcquisitionClock());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = firstMux.SubscribeFirstAvailableAsync(Route(
            [candidate, Candidate(healthy, new SourceChannelId(healthy.Snapshot.Id, "healthy"), "http://local/source")]), caller.Token).AsTask();
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var second = secondMux.SubscribeFirstAvailableAsync(Route([candidate]), caller.Token).AsTask();
        try
        {
            Assert.Equal(2, Assert.Single(graph.GetDiagnostics().Nodes).ReceiverCount);

            // Act
            clock.Advance(TimeSpan.FromSeconds(10));
            await using var fallback = await first.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(sourceLifetime.IsCancellationRequested);
            ready.TrySetResult();
            await using var original = await second.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            // Assert
            Assert.Same(healthy, fallback.Candidate.PhysicalDevice);
            Assert.Same(physical, original.Candidate.PhysicalDevice);
            await physical.Received(1).OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>());
            await fallback.DisposeAsync();
            await original.DisposeAsync();
            Assert.Empty(capacity.GetDiagnostics());
            Assert.Empty(graph.GetDiagnostics().Nodes);
        }
        finally
        {
            ready.TrySetResult();
            await caller.CancelAsync();
            await Record.ExceptionAsync(() => first);
            await Record.ExceptionAsync(() => second);
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }

        async ValueTask<IPhysicalStreamLease> OpenAsync(CancellationToken cancellationToken)
        {
            sourceLifetime = cancellationToken;
            opened.TrySetResult();
            await ready.Task.WaitAsync(cancellationToken);
            return new FakeLease(new BlockingStream());
        }
    }

    /// <summary>Verifies invalid remote manifests and lineups leave a healthy device activated, published, and routable.</summary>
    [Theory]
    [InlineData("manifest", false)]
    [InlineData("manifest", true)]
    [InlineData("lineup", false)]
    [InlineData("lineup", true)]
    public async Task ResolveVirtualAsync_InvalidRemoteControlResponse_PreservesHealthySource(string endpoint, bool unsupportedProtocol)
    {
        // Arrange
        await using var remote = new RejectedLinkSource(HttpStatusCode.Unauthorized)
        {
            InvalidControlEndpoint = endpoint,
            UnsupportedProtocol = unsupportedProtocol
        };
        var directory = Directory.CreateTempSubdirectory("lineup-invalid-link-");
        var store = new StreamingTopologyStore(new TestDbContextFactory(
            new DbContextOptionsBuilder<EpgDbContext>().UseSqlite($"Data Source={Path.Combine(directory.FullName, "topology.db")};Pooling=False").Options));
        var healthy = new FakeDevice(PhysicalDeviceId.New(), fail: false, "station");
        var driver = Substitute.For<IPhysicalTunerDriver>();
        driver.Kind.Returns("fake");
        driver.Validate(Arg.Any<AdapterConfiguration>()).Returns([]);
        driver.CreateAsync(Arg.Any<PhysicalDeviceId>(), Arg.Any<string>(), Arg.Any<AdapterConfiguration>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IPhysicalTunerDevice>(healthy));
        var catalog = new PhysicalDeviceCatalog(new StreamingAdapterRegistry([driver, new LineupLinkPhysicalTunerDriver()], [], []));
        var remoteId = PhysicalDeviceId.New();
        var output = Route([Candidate(healthy, new SourceChannelId(healthy.Snapshot.Id, "station"), "http://local/auto/v7.1")]).VirtualDevice;
        var configuration = new StreamingConfiguration
        {
            PhysicalDevices =
            [
                new PhysicalDeviceDefinition { Id = healthy.Snapshot.Id, Name = "Healthy", Order = 0, Adapter = new AdapterConfiguration("fake", JsonSerializer.SerializeToElement(new { })) },
                new PhysicalDeviceDefinition { Id = remoteId, Name = "Remote", Order = 1, Adapter = remote.Configuration }
            ],
            VirtualDevices = [output]
        };
        var settings = Substitute.For<ILineupSettingsService>();
        settings.Settings.Returns(new LineupSettings { Streaming = configuration });
        var lineups = new PhysicalLineupService(catalog, store);
        var resolver = new StreamingRouteResolver(settings, catalog, lineups, store);

        try
        {
            // Act
            var results = await lineups.RefreshAsync(configuration, TestContext.Current.CancellationToken);
            var route = await resolver.ResolveVirtualAsync(output.Id, "7.1", TestContext.Current.CancellationToken);

            // Assert
            Assert.False(Assert.Single(results, result => result.DeviceId == remoteId).Succeeded);
            Assert.True(Assert.Single(results, result => result.DeviceId == healthy.Snapshot.Id).Succeeded);
            Assert.Same(healthy, catalog.GetRequired(healthy.Snapshot.Id));
            Assert.NotNull(route);
            Assert.Same(healthy, route.PhysicalDevice);
            Assert.Equal(new SourceChannelId(healthy.Snapshot.Id, "station"), route.SourceChannelId);
            Assert.Equal(healthy.Snapshot.Id, Assert.Single(await store.ReadActiveAsync(TestContext.Current.CancellationToken)).Source.Id.PhysicalDeviceId);
        }
        finally
        {
            foreach (var device in catalog.Devices.OfType<IDisposable>())
            {
                device.Dispose();
            }
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Verifies rejected Lineup Link credentials do not prevent acquisition from a healthy equivalent source.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task SubscribeFirstAvailableAsync_RemoteAuthorizationRejected_UsesHealthySource(HttpStatusCode status)
    {
        // Arrange
        await using var remote = new RejectedLinkSource(status);
        using var first = Assert.IsType<LineupLinkPhysicalTunerDevice>(await remote.CreateDeviceAsync());
        var firstChannel = Assert.Single(await first.RefreshLineupAsync(TestContext.Current.CancellationToken)).Id;
        var second = new FakeDevice(PhysicalDeviceId.New(), fail: false);
        var secondChannel = new SourceChannelId(second.Snapshot.Id, "7.1-local");
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance);
        var route = Route([Candidate(first, firstChannel, remote.BaseUri.ToString()), Candidate(second, secondChannel, "http://local/auto/v7.1")]);

        // Act
        await using var selected = await multiplexer.SubscribeFirstAvailableAsync(route, TestContext.Current.CancellationToken);
        await selected.DisposeAsync();

        // Assert
        Assert.Equal(secondChannel, selected.Candidate.SourceChannelId);
        Assert.Equal(secondChannel, Assert.Single(second.Requests));
        Assert.Equal(1, remote.StreamRequestCount);
        Assert.Empty(capacity.GetDiagnostics());
        Assert.Empty(graph.GetDiagnostics().Nodes);
    }

    /// <summary>Verifies a rejected grant without fallback produces a safe non-retryable failure with exact source identity.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task SubscribeFirstAvailableAsync_RemoteAuthorizationRejected_ReportsStructuredFailure(HttpStatusCode status)
    {
        // Arrange
        await using var remote = new RejectedLinkSource(status);
        using var device = Assert.IsType<LineupLinkPhysicalTunerDevice>(await remote.CreateDeviceAsync());
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken)).Id;
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance);

        // Act
        var exception = await Assert.ThrowsAsync<StreamAcquisitionException>(
            async () => await multiplexer.SubscribeFirstAvailableAsync(Route([Candidate(device, channel, remote.BaseUri.ToString())]), TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.Single(exception.CandidateFailures);
        Assert.Equal(channel.PhysicalDeviceId, failure.DeviceId);
        Assert.Equal(channel, failure.ChannelId);
        Assert.Equal(PhysicalStreamFailureCategory.Error, failure.Category);
        Assert.Equal("source_unauthorized", failure.Code);
        Assert.False(failure.Retryable);
        Assert.DoesNotContain("test-token", failure.Message, StringComparison.Ordinal);
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        var physical = Assert.IsType<PhysicalStreamAcquisitionException>(Assert.Single(aggregate.InnerExceptions));
        Assert.IsType<UnauthorizedAccessException>(physical.InnerException);
        Assert.Empty(capacity.GetDiagnostics());
        Assert.Empty(graph.GetDiagnostics().Nodes);
    }

    /// <summary>Verifies stale preferred devices are skipped while a live equivalent candidate remains available.</summary>
    [Fact]
    public async Task ResolveHdHomeRunAsync_StalePreferredDevice_UsesFirstLiveCandidate()
    {
        // Arrange
        var databasePath = Path.Combine(AppContext.BaseDirectory, $"route-failover-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<EpgDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        var store = new StreamingTopologyStore(new TestDbContextFactory(options));
        var staleId = PhysicalDeviceId.New();
        var live = new FakeDevice(PhysicalDeviceId.New(), fail: false, "7.1-live");
        var group = Guid.NewGuid();
        await store.ReconcileAsync(
            staleId,
            [new PhysicalSourceChannel { Id = new SourceChannelId(staleId, "7.1-stale"), ProviderNumber = "7.1", ProviderName = "News" }],
            TestContext.Current.CancellationToken);
        await store.SetIdentityAsync(new SourceChannelId(staleId, "7.1-stale"), null, null, group, TestContext.Current.CancellationToken);
        await store.ReconcileAsync(
            live.Snapshot.Id,
            [new PhysicalSourceChannel
            {
                Id = new SourceChannelId(live.Snapshot.Id, "7.1-live"),
                ProviderNumber = "7.1",
                ProviderName = "News",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["audioCodec"] = "AC4" }
            }],
            TestContext.Current.CancellationToken);
        await store.SetIdentityAsync(new SourceChannelId(live.Snapshot.Id, "7.1-live"), null, null, group, TestContext.Current.CancellationToken);
        var virtualDevice = new VirtualDeviceDefinition
        {
            Id = VirtualDeviceId.New(),
            Name = "Aggregate",
            Adapter = new AdapterConfiguration("hdhomerun", JsonSerializer.SerializeToElement(new { }))
        };
        var configuration = new StreamingConfiguration
        {
            PhysicalDevices =
            [
                Physical(staleId, 0, "stale.local"),
                Physical(live.Snapshot.Id, 1, "live.local")
            ],
            VirtualDevices = [virtualDevice]
        };
        var settings = Substitute.For<ILineupSettingsService>();
        settings.Settings.Returns(new LineupSettings { Streaming = configuration });
        var catalog = new FakeCatalog([live]);
        var resolver = new StreamingRouteResolver(
            settings,
            catalog,
            Substitute.For<IPhysicalLineupService>(),
            store);

        try
        {
            // Act
            var route = await resolver.ResolveVirtualAsync(
                settings.Settings.Streaming.VirtualDevices.Single().Id,
                "7.1",
                TestContext.Current.CancellationToken);

            // Assert
            Assert.NotNull(route);
            Assert.Equal(live.Snapshot.Id, route.PhysicalDevice.Snapshot.Id);
            Assert.Equal(new SourceChannelId(live.Snapshot.Id, "7.1-live"), Assert.Single(route.SourceCandidates));
            Assert.Equal("AC4", Assert.Single(route.Candidates).SourceMetadata["audioCodec"]);
        }
        finally
        {
            File.Delete(databasePath);
        }
    }

    /// <summary>Verifies a failed preferred source releases capacity before the next equivalent source opens.</summary>
    /// <param name="protectedContent">Whether the preferred source reports live content protection.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAsync_PreferredSourceFails_UsesNextCandidateWithoutLeakingCapacity(bool protectedContent)
    {
        // Arrange
        var first = new FakeDevice(PhysicalDeviceId.New(), fail: true) { ProtectedContent = protectedContent };
        var second = new FakeDevice(PhysicalDeviceId.New(), fail: false);
        var firstChannel = new SourceChannelId(first.Snapshot.Id, "7.1-a");
        var secondChannel = new SourceChannelId(second.Snapshot.Id, "7.1-b");
        var capacity = new PhysicalCapacityLeaseRegistry();
        var firstCandidate = Candidate(first, firstChannel, "http://first/auto/v7.1");
        var secondCandidate = Candidate(second, secondChannel, "http://second/auto/v7.1", convertAc4ToAc3: true);
        var route = new ResolvedStreamingRoute
        {
            VirtualDevice = new VirtualDeviceDefinition
            {
                Id = VirtualDeviceId.New(),
                Name = "Aggregate",
                Adapter = new AdapterConfiguration("hdhomerun", JsonSerializer.SerializeToElement(new { }))
            },
            PhysicalDevice = first,
            SourceChannelId = firstChannel,
            SourceCandidates = [firstChannel, secondChannel],
            DiagnosticUri = new Uri("http://first/auto/v7.1"),
            Acquisition = firstCandidate.Acquisition,
            Candidates = [firstCandidate, secondCandidate],
            PhysicalProfile = new PhysicalTranscodeProfile(),
            VirtualProfile = new VirtualTranscodeProfile()
        };
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(
            graph,
            Substitute.For<IMediaProcessFactory>(),
            NullLogger<TunerStreamMultiplexer>.Instance);

        // Act
        await using var selected = await multiplexer.SubscribeFirstAvailableAsync(route, TestContext.Current.CancellationToken);
        await selected.DisposeAsync();

        // Assert
        Assert.Equal(firstChannel, Assert.Single(first.Requests));
        Assert.Equal(secondChannel, Assert.Single(second.Requests));
        Assert.Equal(second.Snapshot.Id, selected.Candidate.PhysicalDevice.Snapshot.Id);
        Assert.Equal(OutputAudioPolicy.Ac3, selected.Candidate.PhysicalProfile.Ac4Audio);
        Assert.Empty(capacity.GetDiagnostics());
    }

    /// <summary>Verifies routes with different candidate sets share the exact physical acquisition they both select.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_OverlappingRoutes_SharesSelectedAcquisition()
    {
        // Arrange
        var unavailable = new FakeDevice(PhysicalDeviceId.New(), fail: true);
        var source = new BlockingStream();
        var shared = new FakeDevice(PhysicalDeviceId.New(), fail: false, streamFactory: () => source);
        var unavailableCandidate = Candidate(unavailable, new SourceChannelId(unavailable.Snapshot.Id, "7.1-a"), "http://first/auto/v7.1");
        var sharedCandidate = Candidate(shared, new SourceChannelId(shared.Snapshot.Id, "7.1-b"), "http://second/auto/v7.1");
        var capacity = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(capacity, NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(
            graph,
            Substitute.For<IMediaProcessFactory>(),
            NullLogger<TunerStreamMultiplexer>.Instance);
        var firstRoute = Route([unavailableCandidate, sharedCandidate]);
        var secondRoute = Route([sharedCandidate]);

        // Act
        await using var first = await multiplexer.SubscribeFirstAvailableAsync(firstRoute, TestContext.Current.CancellationToken);
        await source.WaitForReadAsync(TestContext.Current.CancellationToken);
        await using var second = await multiplexer.SubscribeFirstAvailableAsync(secondRoute, TestContext.Current.CancellationToken);

        // Assert
        Assert.Single(shared.Requests);
        Assert.Equal(2, Assert.Single(graph.GetDiagnostics().Nodes, node => node.Kind == "acquisition").ReceiverCount);
        Assert.Equal(1, Assert.Single(capacity.GetDiagnostics()).ActiveAcquisitions);
    }

    /// <summary>Verifies the capacity pressure policy either reclaims the preferred source's idle warm stream or uses a free lower-priority source.</summary>
    /// <param name="policy">The configured capacity pressure policy.</param>
    /// <param name="fallbackFull">Whether the lower-priority source is also held by an idle warm stream.</param>
    /// <param name="expectPreferred">Whether the preferred source should be selected.</param>
    [Theory]
    [InlineData(CapacityPressurePolicy.PreferSourcePriority, false, true)]
    [InlineData(CapacityPressurePolicy.PreferAvailableCapacity, false, false)]
    [InlineData(CapacityPressurePolicy.PreferAvailableCapacity, true, true)]
    public async Task SubscribeFirstAvailableAsync_PreferredSourceHeldByWarmStream_FollowsCapacityPressurePolicy(CapacityPressurePolicy policy, bool fallbackFull, bool expectPreferred)
    {
        // Arrange
        var preferred = new FakeDevice(PhysicalDeviceId.New(), fail: false, streamFactory: () => new BlockingStream());
        var fallback = new FakeDevice(PhysicalDeviceId.New(), fail: false, streamFactory: () => new BlockingStream());
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance);
        var multiplexer = new TunerStreamMultiplexer(graph, Substitute.For<IMediaProcessFactory>(), NullLogger<TunerStreamMultiplexer>.Instance);
        var warmDevices = fallbackFull ? new[] { preferred, fallback } : new[] { preferred };
        foreach (var device in warmDevices)
        {
            var warmCandidate = Candidate(device, new SourceChannelId(device.Snapshot.Id, "5.1"), "http://warm/auto/v5.1");
            var warm = await graph.AcquirePipelineAsync(warmCandidate.Acquisition, warmCandidate.OpenAsync, [], TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            await warm.DisposeAsync();
        }
        var route = Route(
        [
            Candidate(preferred, new SourceChannelId(preferred.Snapshot.Id, "7.1-a"), "http://first/auto/v7.1"),
            Candidate(fallback, new SourceChannelId(fallback.Snapshot.Id, "7.1-b"), "http://second/auto/v7.1")
        ]);
        route = route with { CapacityPressurePolicy = policy };

        // Act
        await using var selected = await multiplexer.SubscribeFirstAvailableAsync(route, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expectPreferred ? preferred.Snapshot.Id : fallback.Snapshot.Id, selected.Candidate.PhysicalDevice.Snapshot.Id);
        Assert.Equal(warmDevices.Length - (expectPreferred ? 1 : 0), graph.GetDiagnostics().Nodes.Count(node => node.IsWarm));
        await selected.DisposeAsync();
        await graph.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies complete route failure produces a safe structured aggregate with candidate identities.</summary>
    [Fact]
    public async Task SubscribeFirstAvailableAsync_AllSourcesUnavailable_ThrowsStructuredFailure()
    {
        // Arrange
        var first = new FakeDevice(PhysicalDeviceId.New(), fail: true);
        var second = new FakeDevice(PhysicalDeviceId.New(), fail: true);
        var firstCandidate = Candidate(first, new SourceChannelId(first.Snapshot.Id, "7.1-a"), "http://first/auto/v7.1");
        var secondCandidate = Candidate(second, new SourceChannelId(second.Snapshot.Id, "7.1-b"), "http://second/auto/v7.1");
        var multiplexer = new TunerStreamMultiplexer(
            new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance),
            Substitute.For<IMediaProcessFactory>(),
            NullLogger<TunerStreamMultiplexer>.Instance);

        // Act
        var exception = await Assert.ThrowsAsync<StreamAcquisitionException>(
            async () => await multiplexer.SubscribeFirstAvailableAsync(Route([firstCandidate, secondCandidate]), TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal("source_unavailable", exception.Code);
        Assert.True(exception.Retryable);
        Assert.Equal("Every equivalent physical source is currently unavailable.", exception.Message);
        Assert.Collection(
            exception.CandidateFailures,
            failure =>
            {
                Assert.Equal(first.Snapshot.Id, failure.DeviceId);
                Assert.Equal(firstCandidate.SourceChannelId, failure.ChannelId);
                Assert.Equal("source_unavailable", failure.Code);
            },
            failure =>
            {
                Assert.Equal(second.Snapshot.Id, failure.DeviceId);
                Assert.Equal(secondCandidate.SourceChannelId, failure.ChannelId);
                Assert.Equal("source_unavailable", failure.Code);
            });
        Assert.IsType<AggregateException>(exception.InnerException);
    }

    private static ResolvedStreamingRoute Route(IReadOnlyList<ResolvedStreamingCandidate> candidates)
    {
        var preferred = candidates[0];
        return new ResolvedStreamingRoute
        {
            VirtualDevice = new VirtualDeviceDefinition
            {
                Id = VirtualDeviceId.New(),
                Name = "Aggregate",
                Adapter = new AdapterConfiguration("hdhomerun", JsonSerializer.SerializeToElement(new { }))
            },
            PhysicalDevice = preferred.PhysicalDevice,
            SourceChannelId = preferred.SourceChannelId,
            SourceCandidates = candidates.Select(candidate => candidate.SourceChannelId).ToArray(),
            DiagnosticUri = preferred.DiagnosticUri,
            Acquisition = preferred.Acquisition,
            Candidates = candidates,
            PhysicalProfile = preferred.PhysicalProfile,
            VirtualProfile = new VirtualTranscodeProfile()
        };
    }

    private static ResolvedStreamingCandidate Candidate(IPhysicalTunerDevice device, SourceChannelId channel, string diagnosticUri, bool convertAc4ToAc3 = false) =>
        new()
        {
            PhysicalDevice = device,
            SourceChannelId = channel,
            Acquisition = new StreamAcquisitionDescriptor(
                device.Snapshot.Id,
                PhysicalAcquisitionKey.Create(new PhysicalStreamRequest { ChannelId = channel }),
                device.Snapshot.Capacity),
            PhysicalProfile = new PhysicalTranscodeProfile
            {
                Ac4Audio = convertAc4ToAc3 ? OutputAudioPolicy.Ac3 : OutputAudioPolicy.Copy
            },
            DiagnosticUri = new Uri(diagnosticUri)
        };

    private sealed class RejectedLinkSource : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly Guid _virtualDeviceId = Guid.NewGuid();
        private readonly Task _responses;
        private int _streamRequestCount;

        /// <summary>Initializes the rejected link source.</summary>
        /// <param name="status">The status value.</param>
        public RejectedLinkSource(HttpStatusCode status)
        {
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}/");
            reservation.Stop();
            _listener.Prefixes.Add(BaseUri.ToString());
            _listener.Start();
            _responses = RespondAsync(status);
        }

        /// <summary>Gets the base URI.</summary>
        public Uri BaseUri { get; }

        /// <summary>Gets the stream request count.</summary>
        public int StreamRequestCount => Volatile.Read(ref _streamRequestCount);

        /// <summary>Gets or sets the control endpoint that returns an invalid response.</summary>
        public string? InvalidControlEndpoint { get; init; }

        /// <summary>Gets or sets whether the invalid response declares an unsupported protocol.</summary>
        public bool UnsupportedProtocol { get; init; }

        /// <summary>Gets or sets the phase at which stream acquisition stops responding.</summary>
        public string? StalledStreamPhase { get; init; }

        /// <summary>Gets notification that stream acquisition has reached its stalled phase.</summary>
        public TaskCompletionSource StreamStalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets or sets whether the source returns a continuing MPEG-TS body.</summary>
        public bool LiveStream { get; init; }

        /// <summary>Gets the gate controlling the second live packet.</summary>
        public TaskCompletionSource ContinueStream { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the physical adapter configuration for the loopback source.</summary>
        public AdapterConfiguration Configuration => new(LineupLinkProtocol.AdapterKind, JsonSerializer.SerializeToElement(new LineupLinkPhysicalConfiguration
        {
            BaseUrl = BaseUri.ToString(),
            VirtualDeviceId = _virtualDeviceId,
            AccessToken = "test-token",
            TransportSecurity = LineupLinkTransportSecurity.Http
        }));

        /// <summary>Creates device asynchronously.</summary>
        /// <returns>The operation's result.</returns>
        public Task<IPhysicalTunerDevice> CreateDeviceAsync() => new LineupLinkPhysicalTunerDriver().CreateAsync(
            PhysicalDeviceId.New(),
            "Remote",
            Configuration,
            _shutdown.Token).AsTask();

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync();
            try
            {
                await _responses.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
            }
            finally
            {
                _listener.Close();
                _shutdown.Dispose();
            }
        }

        private async Task RespondAsync(HttpStatusCode status)
        {
            while (true)
            {
                var context = await _listener.GetContextAsync().WaitAsync(_shutdown.Token);
                var path = context.Request.Url!.AbsolutePath;
                string payload;
                if (path == LineupLinkProtocol.ManifestPath(_virtualDeviceId))
                {
                    payload = JsonSerializer.Serialize(new LineupLinkManifest { InstanceId = Guid.NewGuid(), VirtualDeviceId = _virtualDeviceId, Name = "Remote", TunerCount = 1 });
                }
                else if (path == LineupLinkProtocol.LineupPath(_virtualDeviceId))
                {
                    payload = JsonSerializer.Serialize(new LineupLinkLineup
                    {
                        VirtualDeviceId = _virtualDeviceId,
                        Channels = [new LineupLinkChannel { Key = "7.1", Number = "7.1", Name = "News" }]
                    });
                }
                else
                {
                    Assert.Equal(LineupLinkProtocol.StreamPath(_virtualDeviceId, "7.1"), path);
                    Interlocked.Increment(ref _streamRequestCount);
                    context.Response.StatusCode = (int)status;
                    if (LiveStream)
                    {
                        try
                        {
                            context.Response.ContentType = LineupLinkProtocol.MpegTsMediaType;
                            context.Response.SendChunked = true;
                            await context.Response.OutputStream.WriteAsync(new byte[] { 0x47 }, _shutdown.Token);
                            await context.Response.OutputStream.FlushAsync(_shutdown.Token);
                            await ContinueStream.Task.WaitAsync(_shutdown.Token);
                            await context.Response.OutputStream.WriteAsync(new byte[] { 0x48 }, _shutdown.Token);
                            await context.Response.OutputStream.FlushAsync(_shutdown.Token);
                            await Task.Delay(Timeout.InfiniteTimeSpan, _shutdown.Token);
                        }
                        finally
                        {
                            context.Response.Close();
                        }
                    }
                    if (StalledStreamPhase is { } phase)
                    {
                        try
                        {
                            if (phase == "error-body")
                            {
                                context.Response.ContentType = "application/json";
                                context.Response.SendChunked = true;
                                await context.Response.OutputStream.WriteAsync("{"u8.ToArray(), _shutdown.Token);
                                await context.Response.OutputStream.FlushAsync(_shutdown.Token);
                            }
                            StreamStalled.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, _shutdown.Token);
                        }
                        finally
                        {
                            context.Response.Close();
                        }
                    }
                    payload = JsonSerializer.Serialize(new LineupLinkError { Code = "unauthorized", Message = "Rejected test-token" });
                }

                if (InvalidControlEndpoint is { } endpoint && path.EndsWith($"/{endpoint}", StringComparison.Ordinal))
                {
                    payload = UnsupportedProtocol
                        ? JsonSerializer.Serialize(new { ProtocolVersion = 999, VirtualDeviceId = _virtualDeviceId, InstanceId = Guid.NewGuid(), Name = "Remote" })
                        : "<html>temporarily unavailable</html>";
                }
                var bytes = Encoding.UTF8.GetBytes(payload);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, _shutdown.Token);
                context.Response.Close();
            }
        }
    }

    private sealed class AcquisitionClock : TimeProvider
    {
        private readonly List<AcquisitionTimer> _timers = [];
        private TimeSpan _elapsed;

        /// <inheritdoc />
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <inheritdoc />
        public override long GetTimestamp() => _elapsed.Ticks;

        /// <summary>Gets the number of pending acquisition deadlines.</summary>
        internal int ActiveTimerCount
        {
            get
            {
                lock (_timers)
                {
                    return _timers.Count;
                }
            }
        }

        /// <inheritdoc />
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new AcquisitionTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Fires one-shot deadlines at the new logical instant.</summary>
        internal void Advance(TimeSpan duration)
        {
            AcquisitionTimer[] elapsed;
            lock (_timers)
            {
                _elapsed += duration;
                elapsed = _timers.Where(timer => timer.Due <= _elapsed).ToArray();
                foreach (var timer in elapsed)
                {
                    _timers.Remove(timer);
                }
            }
            foreach (var timer in elapsed)
            {
                timer.Callback(timer.State);
            }
        }

        private sealed class AcquisitionTimer(AcquisitionClock owner, TimerCallback callback, object? state) : ITimer
        {
            /// <summary>Gets the expiration callback.</summary>
            internal TimerCallback Callback { get; } = callback;
            /// <summary>Gets the callback state.</summary>
            internal object? State { get; } = state;
            /// <summary>Gets the logical deadline.</summary>
            internal TimeSpan Due { get; private set; }

            /// <inheritdoc />
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (owner._timers)
                {
                    owner._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = owner._elapsed + dueTime;
                        owner._timers.Add(this);
                    }
                }
                return true;
            }

            /// <inheritdoc />
            public void Dispose()
            {
                lock (owner._timers)
                {
                    owner._timers.Remove(this);
                }
            }

            /// <inheritdoc />
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeDevice : IPhysicalTunerDevice
    {
        private readonly bool _fail;

        private readonly string? _channelKey;
        private readonly Func<Stream> _streamFactory;

        /// <summary>Initializes the fake device.</summary>
        /// <param name="id">The ID value.</param>
        /// <param name="fail">The fail value.</param>
        /// <param name="channelKey">The channel key value.</param>
        /// <param name="streamFactory">The stream factory value.</param>
        public FakeDevice(PhysicalDeviceId id, bool fail, string? channelKey = null, Func<Stream>? streamFactory = null)
        {
            _fail = fail;
            _channelKey = channelKey;
            _streamFactory = streamFactory ?? (() => new MemoryStream([1]));
            Snapshot = new PhysicalDeviceSnapshot
            {
                Id = id,
                Kind = "fake",
                Name = id.ToString(),
                Capacity = new PhysicalTunerCapacity(1)
            };
        }

        /// <summary>Gets the snapshot.</summary>
        public PhysicalDeviceSnapshot Snapshot { get; }

        /// <summary>Gets the requests.</summary>
        public List<SourceChannelId> Requests { get; } = [];

        /// <summary>Gets whether acquisition reports confirmed content protection.</summary>
        public bool ProtectedContent { get; init; }

        /// <summary>Refreshes lineup asynchronously.</summary>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>The operation's result.</returns>
        public Task<IReadOnlyList<PhysicalSourceChannel>> RefreshLineupAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PhysicalSourceChannel>>(
                _channelKey is null
                    ? []
                    : [new PhysicalSourceChannel { Id = new SourceChannelId(Snapshot.Id, _channelKey), ProviderNumber = "7.1", ProviderName = "News" }]);

        /// <summary>Opens stream asynchronously.</summary>
        /// <param name="request">The request value.</param>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>The operation's result.</returns>
        public ValueTask<IPhysicalStreamLease> OpenStreamAsync(PhysicalStreamRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request.ChannelId);
            return _fail
                ? ValueTask.FromException<IPhysicalStreamLease>(ProtectedContent
                    ? new PhysicalStreamAcquisitionException(
                        PhysicalStreamFailureCategory.ProtectedContent, "protected_content", "Protected source.", false, Snapshot.Id, request.ChannelId)
                    : new IOException("Unavailable"))
                : ValueTask.FromResult<IPhysicalStreamLease>(new FakeLease(_streamFactory()));
        }
    }

    private static PhysicalDeviceDefinition Physical(PhysicalDeviceId id, int order, string address) =>
            new()
            {
                Id = id,
                Name = address,
                Order = order,
                Adapter = new AdapterConfiguration("hdhomerun", JsonSerializer.SerializeToElement(new { Address = address }))
            };

    private sealed class FakeCatalog(IReadOnlyList<IPhysicalTunerDevice> devices) : IPhysicalDeviceCatalog
    {
        /// <summary>Gets the devices.</summary>
        public IReadOnlyList<IPhysicalTunerDevice> Devices { get; } = devices;

        /// <summary>Determines whether configuration current.</summary>
        /// <param name="configuration">Configuration to apply.</param>
        /// <returns>The operation's result.</returns>
        public bool IsConfigurationCurrent(StreamingConfiguration configuration) => true;

        /// <summary>Gets required.</summary>
        /// <param name="deviceId">Identity of the target device.</param>
        /// <returns>The operation's result.</returns>
        public IPhysicalTunerDevice GetRequired(PhysicalDeviceId deviceId) =>
            Devices.Single(device => device.Snapshot.Id == deviceId);

        /// <summary>Applies the fake catalog asynchronously.</summary>
        /// <param name="configuration">Configuration to apply.</param>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>A task that completes when the operation has finished.</returns>
        public Task ApplyAsync(StreamingConfiguration configuration, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        /// <summary>Attempts to publish asynchronously.</summary>
        /// <param name="configuration">Configuration to apply.</param>
        /// <param name="publish">The publish value.</param>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>The operation's result.</returns>
        public async Task<bool> TryPublishAsync(StreamingConfiguration configuration, Func<CancellationToken, Task> publish, CancellationToken cancellationToken = default)
        {
            await publish(cancellationToken);
            return true;
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<EpgDbContext> options) : IDbContextFactory<EpgDbContext>
    {
        /// <summary>Creates db context.</summary>
        /// <returns>The operation's result.</returns>
        public EpgDbContext CreateDbContext() => new(options);

        /// <summary>Creates db context asynchronously.</summary>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>The operation's result.</returns>
        public Task<EpgDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class FakeLease(Stream stream) : IPhysicalStreamLease
    {
        /// <summary>Gets the stream.</summary>
        public Stream Stream { get; } = stream;

        /// <summary>Gets the content type.</summary>
        public string? ContentType => "video/mp2t";

        /// <inheritdoc />
        public async ValueTask DisposeAsync() => await Stream.DisposeAsync();
    }

    private sealed class BlockingStream : Stream
    {
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public override bool CanRead => true;
        /// <inheritdoc />
        public override bool CanSeek => false;
        /// <inheritdoc />
        public override bool CanWrite => false;
        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        /// <summary>Waits for for read asynchronously.</summary>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>A task that completes when the operation has finished.</returns>
        public Task WaitForReadAsync(CancellationToken cancellationToken) => _readStarted.Task.WaitAsync(cancellationToken);

        /// <inheritdoc />
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _readStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Flush() => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
