using System.Collections.Concurrent;
using System.IO.Pipelines;
using Lineup.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Lineup.Core.Tests.Streaming;

/// <summary>Verifies multi-source graph sharing, physical admission and ownership without media processes or hardware.</summary>
public sealed class StreamingCompositionTests
{
    /// <summary>Verifies direct viewers and overlapping compositions acquire each source once and closing compositions preserves direct consumers.</summary>
    [Fact]
    public async Task AcquireComposition_OverlappingCompositions_ShareSourcesAndReleaseOnlyOwnedInputs()
    {
        // Arrange
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(30));
        var registry = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(registry, NullLogger<StreamingSessionGraph>.Instance);
        var device = new Device(2);
        var firstPlan = Plan(device, "wall-one", "a", "b");
        var secondPlan = Plan(device, "wall-two", "a", "b");
        var firstDescriptor = Descriptor(device, firstPlan.ChannelId.ProviderKey) with { Composition = firstPlan };
        var secondDescriptor = Descriptor(device, secondPlan.ChannelId.ProviderKey) with { Composition = secondPlan };
        try
        {
            // Act
            await using var first = await graph.AcquireAsync(firstDescriptor, _ => throw new InvalidOperationException("The graph must orchestrate compositions."), watchdog.Token);
            await using var shared = await graph.AcquireAsync(firstDescriptor, _ => throw new InvalidOperationException("Equivalent walls must share."), watchdog.Token);
            await using var second = await graph.AcquireAsync(secondDescriptor, _ => throw new InvalidOperationException("The graph must orchestrate compositions."), watchdog.Token);
            await using var direct = await graph.AcquireAsync(Descriptor(device, "a"), _ => throw new InvalidOperationException("The source must already be shared."), watchdog.Token);
            var diagnostics = graph.GetDiagnostics();
            await first.DisposeAsync();
            await shared.DisposeAsync();
            await second.DisposeAsync();
            var retained = graph.GetDiagnostics();

            // Assert
            Assert.Equal(2, device.CompositionsOpened);
            Assert.Equal(1, device.Opened["a"]);
            Assert.Equal(1, device.Opened["b"]);
            Assert.Equal(2, Assert.Single(diagnostics.Capacity).ActiveAcquisitions);
            var compositions = diagnostics.Nodes.Where(node => node.Kind == "composition").ToArray();
            Assert.Equal(2, compositions.Length);
            Assert.All(compositions, node => Assert.Equal(2, node.ParentNodeIds.Count));
            Assert.Equal(compositions[0].ParentNodeIds, compositions[1].ParentNodeIds);
            Assert.Equal(1, Assert.Single(retained.Capacity).ActiveAcquisitions);
            Assert.Equal(new SourceChannelId(device.Snapshot.Id, "a"), Assert.Single(retained.Nodes).SourceChannelId);
            Assert.False(device.Disposed.ContainsKey("a"));
            Assert.Equal(1, device.Disposed["b"]);
        }
        finally
        {
            await graph.StopAsync(watchdog.Token);
        }
        Assert.Empty(registry.GetDiagnostics());
    }

    /// <summary>Verifies insufficient group capacity opens no subset of sources and consumes no synthetic outer slot.</summary>
    [Fact]
    public async Task AcquireComposition_InsufficientCapacity_RejectsBeforeOpeningAnySource()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(registry, NullLogger<StreamingSessionGraph>.Instance);
        var device = new Device(1);
        var plan = Plan(device, "wall", "a", "b");
        var descriptor = Descriptor(device, "wall") with { Composition = plan };
        try
        {
            // Act
            var exception = await Record.ExceptionAsync(async () =>
                await graph.AcquireAsync(descriptor, _ => throw new InvalidOperationException("Unexpected outer acquisition."), TestContext.Current.CancellationToken));

            // Assert
            Assert.IsType<StreamCapacityExceededException>(exception);
            Assert.Empty(device.Opened);
            Assert.Empty(registry.GetDiagnostics());
        }
        finally
        {
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies failed compositor startup rolls back dependencies and provisional group reservations.</summary>
    [Fact]
    public async Task AcquireComposition_StartupFailure_ReleasesDependenciesAndCapacity()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(registry, NullLogger<StreamingSessionGraph>.Instance);
        var device = new Device(2) { RejectComposition = true };
        var plan = Plan(device, "wall", "a", "b");
        try
        {
            // Act
            var exception = await Record.ExceptionAsync(async () => await graph.AcquireAsync(
                Descriptor(device, "wall") with { Composition = plan }, _ => throw new InvalidOperationException("Unexpected outer acquisition."), TestContext.Current.CancellationToken));

            // Assert
            Assert.IsType<IOException>(exception);
            Assert.Equal(device.Opened.OrderBy(pair => pair.Key), device.Disposed.OrderBy(pair => pair.Key));
            Assert.Empty(registry.GetDiagnostics());
        }
        finally
        {
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies cancellation during partial startup releases the complete group reservation and every acquired input.</summary>
    [Fact]
    public async Task AcquireComposition_CanceledPartialStartup_RollsBackAllOwnership()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(registry, NullLogger<StreamingSessionGraph>.Instance);
        var device = new Device(2) { BlockAfterFirstInput = true };
        var plan = Plan(device, "wall", "a", "b");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = graph.AcquireAsync(Descriptor(device, "wall") with { Composition = plan },
            _ => throw new InvalidOperationException("Unexpected outer acquisition."), cancellation.Token).AsTask();
        try
        {
            await device.FirstInputAcquired.Task.WaitAsync(TestContext.Current.CancellationToken);

            // Act
            cancellation.Cancel();
            var failure = await Record.ExceptionAsync(() => pending);

            // Assert
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.Equal(1, device.Opened["a"]);
            Assert.Equal(1, device.Disposed["a"]);
            Assert.False(device.Opened.ContainsKey("b"));
            Assert.Empty(registry.GetDiagnostics());
        }
        finally
        {
            cancellation.Cancel();
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies processing inputs receive bounded startup grace without disabling steady-state age eviction.</summary>
    [Fact]
    public async Task AcquireComposition_DecoderInput_PreservesStartupThenEnforcesAge()
    {
        // Arrange
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var registry = new PhysicalCapacityLeaseRegistry();
        var graph = new StreamingSessionGraph(registry, NullLogger<StreamingSessionGraph>.Instance, clock);
        var device = new Device(1) { BlockAfterFirstInput = true };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var pending = graph.AcquireAsync(Descriptor(device, "wall") with { Composition = Plan(device, "wall", "a") },
            _ => throw new InvalidOperationException("Unexpected outer acquisition."), lifetime.Token).AsTask();
        try
        {
            await device.FirstInputAcquired.Task.WaitAsync(lifetime.Token);
            var input = Assert.IsAssignableFrom<IPhysicalStreamLease>(device.FirstInput);
            await device.Sources["a"].Writer.WriteAsync(new byte[] { 0x47, 1, 2, 3 }, lifetime.Token);
            await WaitForBufferedInputAsync();

            // Act
            clock.Advance(TimeSpan.FromSeconds(6));
            var bytes = new byte[4];
            await input.Stream.ReadExactlyAsync(bytes, lifetime.Token);

            // Assert
            Assert.Equal(new byte[] { 0x47, 1, 2, 3 }, bytes);
            Assert.Equal(0, graph.GetDiagnostics().BufferEvictions);

            // Act
            clock.Advance(TimeSpan.FromSeconds(29));
            await device.Sources["a"].Writer.WriteAsync(new byte[] { 0x47, 4, 5, 6 }, lifetime.Token);
            await WaitForBufferedInputAsync();
            clock.Advance(TimeSpan.FromSeconds(5));

            // Assert
            await Assert.ThrowsAsync<IOException>(() => input.Stream.ReadAsync(new byte[1], lifetime.Token).AsTask());
            Assert.Equal(1, graph.GetDiagnostics().BufferEvictions);
        }
        finally
        {
            lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
        Assert.Empty(registry.GetDiagnostics());

        async Task WaitForBufferedInputAsync()
        {
            while (graph.GetDiagnostics().BufferedBytes < 4)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }
    }

    /// <summary>Verifies switching overlapping compositions reuses requested sources and reclaims only unrelated idle capacity, including a retained old composition.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireComposition_WarmSources_ReusesOverlapAtCapacity(bool retainWall)
    {
        // Arrange
        await using var fixture = new RetentionFixture(4);
        var first = await fixture.OpenAsync("first", retainWall, "a", "b", "c", "d");
        await first.DisposeAsync();

        // Act
        await using var second = await fixture.OpenAsync("second", false, "a", "b", "c", "e");
        var diagnostics = fixture.Graph.GetDiagnostics();

        // Assert
        Assert.All(new[] { "a", "b", "c", "e" }, source => Assert.Equal(1, fixture.Device.Opened[source]));
        Assert.Equal(1, fixture.Device.Disposed["d"]);
        Assert.False(fixture.Device.Disposed.ContainsKey("a"));
        Assert.Equal(4, Assert.Single(diagnostics.Capacity).ActiveAcquisitions);
        Assert.Single(diagnostics.Nodes, node => node.Kind == "composition");
    }

    /// <summary>Verifies physical pressure does not discard more independently warm sources than the requested composition needs.</summary>
    [Fact]
    public async Task AcquireComposition_CapacityPressure_ReclaimsOnlyNeededIdleSource()
    {
        // Arrange
        await using var fixture = new RetentionFixture(4);
        var first = await fixture.OpenAsync("first", false, "a", "b", "c", "d");
        await first.DisposeAsync();

        // Act
        await using var second = await fixture.OpenAsync("second", false, "a", "e");

        // Assert
        Assert.Single(fixture.Device.Disposed);
        Assert.False(fixture.Device.Disposed.ContainsKey("a"));
        Assert.Equal(1, fixture.Device.Opened["a"]);
        Assert.Equal(2, fixture.Graph.GetDiagnostics().Nodes.Count(node => node.IsWarm));
        Assert.Equal(4, Assert.Single(fixture.Graph.GetDiagnostics().Capacity).ActiveAcquisitions);
    }

    /// <summary>Verifies an independently warm source survives a direct viewer leaving and expires without warm traffic renewing its deadline.</summary>
    [Fact]
    public async Task AcquireComposition_WarmSource_DirectViewerReusesThenExpires()
    {
        // Arrange
        await using var fixture = new RetentionFixture(1);
        var wall = await fixture.OpenAsync("wall", false, "a");
        await wall.DisposeAsync();
        await fixture.Clock.WaitForTimerAsync(TimeSpan.FromSeconds(30), fixture.Token);
        var warm = Assert.Single(fixture.Graph.GetDiagnostics().Nodes);
        Assert.True(warm.IsWarm);
        Assert.Equal(0, warm.ReceiverCount);
        Assert.Equal(0, fixture.Graph.GetDiagnostics().BufferedBytes);
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));

        // Act
        var direct = await fixture.Graph.AcquireAsync(Descriptor(fixture.Device, "a"), _ => throw new InvalidOperationException("The source must be reused."), fixture.Token);
        await direct.DisposeAsync();
        await fixture.Clock.WaitForTimerAsync(TimeSpan.FromSeconds(30), fixture.Token);
        fixture.Clock.Advance(TimeSpan.FromSeconds(29));
        await fixture.Device.Sources["a"].Writer.WriteAsync(new byte[] { 0x47, 1, 2, 3 }, fixture.Token);

        // Assert
        Assert.True(Assert.Single(fixture.Graph.GetDiagnostics().Nodes).IsWarm);
        Assert.False(fixture.Device.Disposed.ContainsKey("a"));
        Assert.Equal(1, fixture.Device.Opened["a"]);

        // Act
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.WaitUntilAsync(() => fixture.Graph.GetDiagnostics().Nodes.Count == 0);

        // Assert
        Assert.Equal(1, fixture.Device.Disposed["a"]);
        Assert.Empty(fixture.Graph.GetDiagnostics().Capacity);
        Assert.Equal(0, fixture.Graph.GetDiagnostics().BufferedBytes);
    }

    /// <summary>Verifies a directly viewed source is retained before any composition has used it and can be reused by a later composition.</summary>
    [Fact]
    public async Task AcquireComposition_PreviouslyDirectSource_ReusesIndependentRetention()
    {
        // Arrange
        await using var fixture = new RetentionFixture(1);
        var request = new PhysicalStreamRequest { ChannelId = new(fixture.Device.Snapshot.Id, "a") };
        var direct = await fixture.Graph.AcquireAsync(Descriptor(fixture.Device, "a"),
            async token => Assert.IsAssignableFrom<IStreamSourceLease>(await fixture.Device.OpenStreamAsync(request, token)), fixture.Token);
        await direct.DisposeAsync();

        // Act
        await using var wall = await fixture.OpenAsync("wall", false, "a");

        // Assert
        Assert.Equal(1, fixture.Device.Opened["a"]);
        Assert.False(fixture.Device.Disposed.ContainsKey("a"));
        Assert.Equal(1, Assert.Single(fixture.Graph.GetDiagnostics().Capacity).ActiveAcquisitions);
    }

    /// <summary>Verifies explicit zero retention closes sources with the last composition.</summary>
    [Fact]
    public async Task AcquireComposition_ZeroSourceRetention_ReleasesImmediately()
    {
        // Arrange
        await using var fixture = new RetentionFixture(2, TimeSpan.Zero);
        var wall = await fixture.OpenAsync("wall", false, "a", "b");

        // Act
        await wall.DisposeAsync();

        // Assert
        Assert.Empty(fixture.Graph.GetDiagnostics().Nodes);
        Assert.Empty(fixture.Graph.GetDiagnostics().Capacity);
        Assert.Equal(2, fixture.Device.Disposed.Count);
    }

    /// <summary>Verifies independent source retention does not change nonparticipating physical tuners' existing subscription policies.</summary>
    [Fact]
    public async Task AcquireAsync_OrdinaryDevice_DoesNotInheritSourceRetention()
    {
        // Arrange
        await using var fixture = new RetentionFixture(1);
        var ordinary = Substitute.For<IPhysicalTunerDevice>();
        var released = false;
        var descriptor = Descriptor(fixture.Device, "ordinary") with { Runtime = ordinary };
        var viewer = await fixture.Graph.AcquireAsync(descriptor,
            _ => ValueTask.FromResult<IStreamSourceLease>(new Lease([], () => released = true)), fixture.Token);

        // Act
        await viewer.DisposeAsync();

        // Assert
        Assert.True(released);
        Assert.Empty(fixture.Graph.GetDiagnostics().Nodes);
        Assert.Empty(fixture.Graph.GetDiagnostics().Capacity);
    }

    /// <summary>Verifies warm source failure and graph shutdown release retained acquisitions before their idle deadline.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireComposition_WarmSource_FailureOrShutdownReleasesImmediately(bool stopGraph)
    {
        // Arrange
        await using var fixture = new RetentionFixture(1);
        var wall = await fixture.OpenAsync("wall", false, "a");
        await wall.DisposeAsync();
        Assert.True(Assert.Single(fixture.Graph.GetDiagnostics().Nodes).IsWarm);

        // Act
        if (stopGraph)
        {
            await fixture.Graph.StopAsync(fixture.Token);
        }
        else
        {
            await fixture.Device.Sources["a"].Writer.CompleteAsync();
            await fixture.WaitUntilAsync(() => fixture.Graph.GetDiagnostics().Nodes.Count == 0);
        }

        // Assert
        Assert.Equal(1, fixture.Device.Disposed["a"]);
        Assert.Empty(fixture.Graph.GetDiagnostics().Capacity);
    }

    /// <summary>Verifies requested sources cannot expire during another source's startup, while cancellation restores their original expired deadline.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AcquireComposition_PendingSwitch_ProtectsSourcesWithoutRenewingDeadline(bool cancelStartup, bool expireWhileReserved)
    {
        // Arrange
        await using var fixture = new RetentionFixture(3);
        var wall = await fixture.OpenAsync("first", false, "a", "b");
        await wall.DisposeAsync();
        fixture.Device.BlockAfterFirstInput = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var pending = fixture.OpenWithCancellationAsync("second", false, ["new", "a", "b"], cancellation.Token);
        await fixture.Device.FirstInputAcquired.Task.WaitAsync(fixture.Token);

        // Act
        fixture.Clock.Advance(TimeSpan.FromSeconds(expireWhileReserved ? 31 : 10));
        if (expireWhileReserved)
        {
            await fixture.WaitUntilAsync(() => fixture.Graph.GetDiagnostics().Nodes.Where(node => node.SourceChannelId?.ProviderKey is "a" or "b").All(node => !node.IsWarm));
        }

        // Assert
        Assert.False(fixture.Device.Disposed.ContainsKey("a"));
        Assert.False(fixture.Device.Disposed.ContainsKey("b"));

        // Act
        if (cancelStartup)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            if (!expireWhileReserved)
            {
                Assert.False(fixture.Device.Disposed.ContainsKey("a"));
                fixture.Clock.Advance(TimeSpan.FromSeconds(20));
                await fixture.WaitUntilAsync(() => fixture.Device.Disposed.ContainsKey("a") && fixture.Device.Disposed.ContainsKey("b"));
            }

            // Assert
            Assert.Equal(1, fixture.Device.Disposed["a"]);
            Assert.Equal(1, fixture.Device.Disposed["b"]);
        }
        else
        {
            fixture.Device.ContinueStartup.TrySetResult();
            await using var second = await pending;

            // Assert
            Assert.Equal(1, fixture.Device.Opened["a"]);
            Assert.Equal(1, fixture.Device.Opened["b"]);
            Assert.False(fixture.Device.Disposed.ContainsKey("a"));
        }
    }

    /// <summary>Verifies composition admission reclaims an idle warm transform chain, including the acquisition that only feeds it.</summary>
    [Fact]
    public async Task AcquireComposition_CapacityPressure_ReclaimsIdleTransformChain()
    {
        // Arrange
        await using var fixture = new RetentionFixture(2);
        var request = new PhysicalStreamRequest { ChannelId = new(fixture.Device.Snapshot.Id, "x") };
        var direct = await fixture.Graph.AcquirePipelineAsync(Descriptor(fixture.Device, "x"),
            async token => Assert.IsAssignableFrom<IStreamSourceLease>(await fixture.Device.OpenStreamAsync(request, token)),
            [new(new StreamTransformKey("mpegts", "warm"), new IdleTransform())], TimeSpan.FromSeconds(30), fixture.Token);
        await direct.DisposeAsync();

        // Act
        await using var wall = await fixture.OpenAsync("wall", false, "a", "b");

        // Assert
        Assert.Equal(1, fixture.Device.Disposed["x"]);
        Assert.DoesNotContain(fixture.Graph.GetDiagnostics().Nodes, node => node.Kind == "transform");
        Assert.Equal(2, Assert.Single(fixture.Graph.GetDiagnostics().Capacity).ActiveAcquisitions);
    }

    /// <summary>Verifies composition capacity checks count only available inputs and reserve nothing.</summary>
    [Fact]
    public void CanAcquireWithoutReclaim_Composition_CountsOnlyAvailableInputs()
    {
        // Arrange
        var device = new Device(1);
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance);
        var plan = Plan(device, "wall", "a", "b");
        var partial = Descriptor(device, "wall") with { Composition = plan with { Inputs = [plan.Inputs[0], plan.Inputs[1] with { Available = false }] } };
        var complete = Descriptor(device, "wall") with { Composition = plan };

        // Act
        var partialAllowed = graph.CanAcquireWithoutReclaim(partial);
        var completeAllowed = graph.CanAcquireWithoutReclaim(complete);

        // Assert
        Assert.True(partialAllowed);
        Assert.False(completeAllowed);
        Assert.Empty(graph.GetDiagnostics().Capacity);
        Assert.Empty(device.Opened);
    }

    /// <summary>Verifies active sources are never evicted to satisfy a different composition's reservation.</summary>
    [Fact]
    public async Task AcquireComposition_ActiveSources_AreNotReclaimed()
    {
        // Arrange
        await using var fixture = new RetentionFixture(2);
        await using var active = await fixture.OpenAsync("first", false, "a", "b");

        // Act
        var error = await Record.ExceptionAsync(() => fixture.OpenAsync("second", false, "a", "c"));

        // Assert
        Assert.IsType<StreamCapacityExceededException>(error);
        Assert.False(fixture.Device.Opened.ContainsKey("c"));
        Assert.Empty(fixture.Device.Disposed);
        Assert.Equal(2, Assert.Single(fixture.Graph.GetDiagnostics().Capacity).ActiveAcquisitions);
    }

    /// <summary>Verifies generic composition does not imply retention or require a video-grid layout.</summary>
    [Fact]
    public async Task AcquireComposition_WithoutRetentionCapability_ReleasesInputsImmediately()
    {
        // Arrange
        var device = new Device(2);
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance, TimeProvider.System, null,
            sourceKeepWarmPeriod: () => throw new InvalidOperationException("Composition alone must not opt into retention."));
        var descriptor = Descriptor(device, "combined") with
        {
            Composition = new PhysicalStreamComposition
            {
                ChannelId = new(device.Snapshot.Id, "combined"),
                Revision = "generic",
                Inputs =
                [
                    new(new PhysicalStreamRequest { ChannelId = new(device.Snapshot.Id, "input-one") }, true),
                    new(new PhysicalStreamRequest { ChannelId = new(device.Snapshot.Id, "input-two") }, true)
                ]
            }
        };
        try
        {
            // Act
            var combined = await graph.AcquireAsync(descriptor, _ => throw new InvalidOperationException("Core must orchestrate dependencies."), TestContext.Current.CancellationToken);
            await combined.DisposeAsync();

            // Assert
            Assert.Equal(1, device.CompositionsOpened);
            Assert.Equal(2, device.Disposed.Count);
            Assert.Empty(graph.GetDiagnostics().Nodes);
            Assert.Empty(graph.GetDiagnostics().Capacity);
        }
        finally
        {
            await graph.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies an adapter can opt into source retention without implementing composition.</summary>
    [Fact]
    public async Task AcquireAsync_RetentionWithoutComposition_ReusesSourceUntilHostDeadline()
    {
        // Arrange
        await using var fixture = new RetentionFixture(1);
        var runtime = Substitute.For<IPhysicalTunerDevice, IPhysicalStreamRetentionCapability>();
        var descriptor = Descriptor(fixture.Device, "station:alpha") with { Runtime = runtime };
        var policy = Assert.IsAssignableFrom<IPhysicalStreamRetentionCapability>(runtime);
        policy.CanRetainSource(descriptor.AcquisitionKey.ChannelId).Returns(true);
        var starts = 0;
        ValueTask<IStreamSourceLease> Open(CancellationToken token)
        {
            starts++;
            return ValueTask.FromResult<IStreamSourceLease>(new Lease([], () => { }));
        }
        var first = await fixture.Graph.AcquireAsync(descriptor, Open, fixture.Token);
        await first.DisposeAsync();
        await fixture.Clock.WaitForTimerAsync(TimeSpan.FromSeconds(30), fixture.Token);

        // Act
        var second = await fixture.Graph.AcquireAsync(descriptor, Open, fixture.Token);
        await second.DisposeAsync();
        await fixture.Clock.WaitForTimerAsync(TimeSpan.FromSeconds(30), fixture.Token);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await fixture.WaitUntilAsync(() => fixture.Graph.GetDiagnostics().Nodes.Count == 0);

        // Assert
        Assert.False(runtime is IPhysicalStreamCompositionCapability);
        Assert.Equal(1, starts);
        Assert.Empty(fixture.Graph.GetDiagnostics().Capacity);
    }

    /// <summary>Verifies one adapter may opt in one source and opt out another without changing composition support.</summary>
    [Fact]
    public async Task AcquireComposition_PerSourceRetention_PreservesOnlyEligibleInput()
    {
        // Arrange
        await using var fixture = new RetentionFixture(2);
        fixture.Device.RetentionEligibility = source => source.ProviderKey == "eligible";
        var combined = await fixture.OpenAsync("combined", false, "eligible", "unretained");

        // Act
        await combined.DisposeAsync();

        // Assert
        var retained = Assert.Single(fixture.Graph.GetDiagnostics().Nodes);
        Assert.Equal("eligible", retained.SourceChannelId?.ProviderKey);
        Assert.True(retained.IsWarm);
        Assert.Equal(1, fixture.Device.Disposed["unretained"]);
        Assert.False(fixture.Device.Disposed.ContainsKey("eligible"));
        Assert.Equal(1, Assert.Single(fixture.Graph.GetDiagnostics().Capacity).ActiveAcquisitions);
    }

    private static StreamAcquisitionDescriptor Descriptor(Device device, string key) =>
        new(device.Snapshot.Id, PhysicalAcquisitionKey.Create(new PhysicalStreamRequest { ChannelId = new(device.Snapshot.Id, key) }), device.Snapshot.Capacity) { Runtime = device };

    private static PhysicalStreamComposition Plan(Device device, string key, params string[] sources) => new()
    {
        ChannelId = new(device.Snapshot.Id, key),
        Revision = string.Join(",", sources),
        Inputs = sources.Select(source => new PhysicalCompositionInput(new PhysicalStreamRequest { ChannelId = new(device.Snapshot.Id, source) }, true)).ToArray(),
        Tiles = sources.Select((source, index) => new PhysicalCompositionTile(source, (double)index / sources.Length, 0, 1d / sources.Length, 1)).ToArray()
    };

    private class Device(int capacity) : IPhysicalTunerDevice, IPhysicalStreamCompositionCapability
    {
        /// <inheritdoc />
        public PhysicalDeviceSnapshot Snapshot { get; } = new() { Id = PhysicalDeviceId.New(), Name = "Synthetic", Kind = "synthetic", Capacity = new(capacity) };
        /// <summary>Gets opened source counts.</summary>
        public ConcurrentDictionary<string, int> Opened { get; } = new(StringComparer.Ordinal);
        /// <summary>Gets released source counts.</summary>
        public ConcurrentDictionary<string, int> Disposed { get; } = new(StringComparer.Ordinal);
        /// <summary>Gets the controlled source producer pipes.</summary>
        public ConcurrentDictionary<string, Pipe> Sources { get; } = new(StringComparer.Ordinal);
        /// <summary>Gets the captured decoder subscription at the partial-startup barrier.</summary>
        public IPhysicalStreamLease? FirstInput { get; private set; }
        /// <summary>Gets or sets the controlled startup failure.</summary>
        public bool RejectComposition { get; init; }
        /// <summary>Gets or sets the controlled partial-startup barrier.</summary>
        public bool BlockAfterFirstInput { get; set; }
        /// <summary>Gets completion of the first graph-owned source acquisition.</summary>
        public TaskCompletionSource FirstInputAcquired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Gets the controlled release of partial composition startup.</summary>
        public TaskCompletionSource ContinueStartup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Gets the number of compositor producers.</summary>
        public int CompositionsOpened { get; private set; }
        /// <inheritdoc />
        public Task<IReadOnlyList<PhysicalSourceChannel>> RefreshLineupAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PhysicalSourceChannel>>([]);
        /// <inheritdoc />
        public ValueTask<IPhysicalStreamLease> OpenStreamAsync(PhysicalStreamRequest request, CancellationToken cancellationToken = default)
        {
            Opened.AddOrUpdate(request.ChannelId.ProviderKey, 1, (_, value) => value + 1);
            var source = new Pipe();
            Sources[request.ChannelId.ProviderKey] = source;
            return ValueTask.FromResult<IPhysicalStreamLease>(new Lease([], () => Disposed.AddOrUpdate(request.ChannelId.ProviderKey, 1, (_, value) => value + 1), source));
        }
        /// <inheritdoc />
        public Task<PhysicalStreamComposition?> ResolveCompositionAsync(PhysicalStreamRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Tests supply an immutable plan directly.");
        /// <inheritdoc />
        public async ValueTask<IPhysicalStreamLease> OpenCompositionAsync(
            PhysicalStreamComposition composition, Func<PhysicalStreamRequest, CancellationToken, ValueTask<IPhysicalStreamLease>> acquireInput,
            HardwareEncodingSettings encoding, CancellationToken cancellationToken)
        {
            var inputs = new List<IPhysicalStreamLease>();
            try
            {
                foreach (var input in composition.Inputs)
                {
                    inputs.Add(await acquireInput(input.Request, cancellationToken));
                    if (inputs.Count == 1 && BlockAfterFirstInput)
                    {
                        FirstInput = inputs[0];
                        FirstInputAcquired.TrySetResult();
                        await ContinueStartup.Task.WaitAsync(cancellationToken);
                    }
                }
                if (RejectComposition)
                {
                    throw new IOException("Controlled compositor startup failure.");
                }
                CompositionsOpened++;
                return new Lease(inputs, () => { });
            }
            catch
            {
                foreach (var input in inputs)
                {
                    await input.DisposeAsync();
                }
                throw;
            }
        }
    }

    private sealed class RetainingDevice(int capacity) : Device(capacity), IPhysicalStreamRetentionCapability
    {
        /// <summary>Gets or sets the independently declared per-source eligibility policy.</summary>
        public Func<SourceChannelId, bool> RetentionEligibility { get; set; } = _ => true;

        /// <inheritdoc />
        public bool CanRetainSource(SourceChannelId channelId) => channelId.PhysicalDeviceId == Snapshot.Id && RetentionEligibility(channelId);
    }

    private sealed class IdleTransform : IStreamTransform
    {
        /// <inheritdoc />
        public ValueTask<IStreamSourceLease> StartAsync(Stream input, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IStreamSourceLease>(new Lease([], () => { }));
    }

    private sealed class RetentionFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        /// <summary>Creates a graph with bounded independent source retention.</summary>
        public RetentionFixture(int capacity, TimeSpan? retention = null)
        {
            _lifetime.CancelAfter(TimeSpan.FromSeconds(30));
            Device = new(capacity);
            Graph = new(new PhysicalCapacityLeaseRegistry(), NullLogger<StreamingSessionGraph>.Instance, Clock, null,
                sourceKeepWarmPeriod: () => retention ?? TimeSpan.FromSeconds(30));
        }

        /// <summary>Gets the controlled idle clock.</summary>
        public ControlledTimeProvider Clock { get; } = new();
        /// <summary>Gets the graph under test.</summary>
        public StreamingSessionGraph Graph { get; }
        /// <summary>Gets the owned synthetic device.</summary>
        public RetainingDevice Device { get; }
        /// <summary>Gets the bounded test lifetime.</summary>
        public CancellationToken Token => _lifetime.Token;

        /// <summary>Opens a synthetic composition with the requested sources.</summary>
        public Task<IStreamSessionLease> OpenAsync(string key, bool retainWall, params string[] sources) => OpenWithCancellationAsync(key, retainWall, sources, Token);

        /// <summary>Opens a wall using an independently cancelable caller.</summary>
        public Task<IStreamSessionLease> OpenWithCancellationAsync(string key, bool retainWall, string[] sources, CancellationToken token) =>
            Graph.AcquirePipelineAsync(Descriptor(Device, key) with { Composition = Plan(Device, key, sources) },
                _ => throw new InvalidOperationException("The graph must orchestrate compositions."), [], retainWall ? TimeSpan.FromSeconds(30) : TimeSpan.Zero, token).AsTask();

        /// <summary>Waits for an asynchronous ownership transition without advancing the idle clock.</summary>
        public async Task WaitUntilAsync(Func<bool> condition)
        {
            while (!condition())
            {
                Token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            try
            {
                await Graph.StopAsync(TestContext.Current.CancellationToken);
            }
            finally
            {
                _lifetime.Dispose();
            }
        }
    }

    private sealed class Lease(IReadOnlyList<IPhysicalStreamLease> inputs, Action released, Pipe? source = null) : IPhysicalStreamLease, IStreamSourceLease
    {
        private readonly Pipe _pipe = source ?? new();
        private int _disposed;
        /// <inheritdoc />
        public Stream Stream => _pipe.Reader.AsStream();
        /// <inheritdoc />
        public string? ContentType => "video/mp2t";
        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            foreach (var input in inputs)
            {
                await input.DisposeAsync();
            }
            await _pipe.Writer.CompleteAsync();
            await _pipe.Reader.CompleteAsync();
            released();
        }
    }
}
