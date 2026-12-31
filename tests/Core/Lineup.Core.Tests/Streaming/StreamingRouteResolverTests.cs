using System.Text.Json;
using Lineup.Core.Settings;
using Lineup.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Lineup.Core.Tests.Streaming;

/// <summary>Verifies lazy lineup initialization recovers without caching unsuccessful refreshes.</summary>
public sealed class StreamingRouteResolverTests
{
    /// <summary>Verifies refreshed composition revisions change shared media identity, while display-name-only edits do not.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_CompositionRevision_IsPartOfAcquisitionIdentity()
    {
        // Arrange
        using var fixture = new Fixture(compositions: true);
        var physical = fixture.AddPhysical("2000.1");
        fixture.Configure(physical);
        var revision = "first";
        var name = "Wall";
        fixture.Composition = request => Task.FromResult<PhysicalStreamComposition?>(new()
        {
            ChannelId = request.ChannelId,
            DisplayName = name,
            Revision = revision,
            Inputs = [],
            Tiles = []
        });
        var original = (await fixture.ResolveAsync("2000.1"))!;

        // Act
        name = "Renamed";
        var renamed = (await fixture.ResolveAsync("2000.1"))!;
        revision = "changed";
        var changed = (await fixture.ResolveAsync("2000.1"))!;

        // Assert
        Assert.Equal(original.Acquisition.AcquisitionKey, renamed.Acquisition.AcquisitionKey);
        Assert.NotEqual(original.Acquisition.AcquisitionKey, changed.Acquisition.AcquisitionKey);
        Assert.Equal("Renamed", changed.Acquisition.Composition!.DisplayName);
    }

    /// <summary>Verifies a rejected secondary wall cannot prevent a healthy preferred source from being resolved.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_CompositionLookupFailure_RemainsCandidateSpecific()
    {
        // Arrange
        using var fixture = new Fixture(compositions: true);
        var first = fixture.AddPhysical("2000.1");
        var second = fixture.AddPhysical("2000.1");
        fixture.Configure(first, second);
        await fixture.ResolveAsync("2000.1");
        var topology = await fixture.Store.ReadActiveAsync(TestContext.Current.CancellationToken);
        await fixture.Store.GroupChannelsAsync(topology, topology.Select(channel => channel.Source.Id).ToArray(), TestContext.Current.CancellationToken);
        fixture.Composition = request => request.ChannelId.PhysicalDeviceId == second.Id
            ? Task.FromException<PhysicalStreamComposition?>(new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.InvalidInput,
                "protect_authorization_failed", "The integration key cannot read this view.", false, second.Id, request.ChannelId))
            : Task.FromResult<PhysicalStreamComposition?>(null);

        // Act
        var route = (await fixture.ResolveAsync("2000.1"))!;
        var failure = await Assert.ThrowsAsync<PhysicalStreamAcquisitionException>(async () => await route.Candidates[1].OpenAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(first.Id, route.PhysicalDevice.Snapshot.Id);
        Assert.Equal(2, route.Candidates.Count);
        Assert.True(route.Candidates[0].Acquisition.EnforceCapacity);
        Assert.False(route.Candidates[1].Acquisition.EnforceCapacity);
        Assert.Equal("protect_authorization_failed", failure.Code);
        await route.Candidates[1].PhysicalDevice.DidNotReceive().OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies physical acquisition process identities reach graph diagnostics without exposing acquisition URLs.</summary>
    [Fact]
    public async Task OpenAsync_ForwardsPhysicalResourceIdentityAndOwnership()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Configure(fixture.AddPhysical("1000"));
        var route = (await fixture.ResolveAsync("1000"))!;
        using var stream = new MemoryStream([1, 2, 3]);
        var physical = Substitute.For<IPhysicalStreamLease>();
        physical.Stream.Returns(stream);
        physical.ResourceIds.Returns(["process:camera"]);
        route.PhysicalDevice.OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>()).Returns(physical);

        // Act
        await using (var source = await route.OpenAsync(TestContext.Current.CancellationToken))
        {
            // Assert
            Assert.Same(stream, source.Stream);
            Assert.Equal(["process:camera"], source.ResourceIds);
        }
        await physical.Received(1).DisposeAsync();
    }

    /// <summary>Verifies an initially empty topology recovers on the next tune, including after status polling activates the device.</summary>
    [Theory]
    [InlineData("activation", false)]
    [InlineData("activation", true)]
    [InlineData("lineup", false)]
    [InlineData("lineup", true)]
    public async Task ResolveVirtualAsync_InitialFailure_RetriesUntilLineupCommits(string failure, bool pollStatus)
    {
        // Arrange
        using var fixture = new Fixture();
        var device = fixture.AddPhysical("7.1");
        fixture.SetUnavailable(device.Id, failure, true);
        var configuration = fixture.Configure(device);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => fixture.ResolveAsync("7.1"));
        fixture.SetUnavailable(device.Id, failure, false);
        if (pollStatus)
        {
            await new PhysicalDeviceStatusService(fixture.Catalog).RefreshAsync(configuration, TestContext.Current.CancellationToken);
        }
        Assert.Empty(await fixture.Store.ReadActiveAsync(TestContext.Current.CancellationToken));

        // Act
        var recovered = await fixture.ResolveAsync("7.1");
        var repeated = await fixture.ResolveAsync("7.1");

        // Assert
        Assert.NotNull(recovered);
        Assert.NotNull(repeated);
        Assert.Same(configuration, fixture.Settings.Streaming);
        Assert.Equal(new SourceChannelId(device.Id, "7.1"), recovered.SourceChannelId);
        Assert.Equal(recovered.SourceChannelId, repeated.SourceChannelId);
        Assert.Equal(2, fixture.RefreshCount);
        Assert.Equal(failure == "activation" ? 2 : 1, fixture.ActivationCounts[device.Id]);
        Assert.Equal(failure == "activation" ? 1 : 2, fixture.LineupCounts[device.Id]);
        Assert.Single(await fixture.Store.ReadActiveAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Verifies healthy routes remain usable while another device fails and the incomplete configuration remains retryable.</summary>
    [Theory]
    [InlineData("activation")]
    [InlineData("lineup")]
    public async Task ResolveVirtualAsync_PartialFailure_ServesHealthyRouteAndRecoversMissingRoute(string failure)
    {
        // Arrange
        using var fixture = new Fixture();
        var failed = fixture.AddPhysical("7.1");
        var healthy = fixture.AddPhysical("9.1");
        fixture.Configure(failed, healthy);
        fixture.SetUnavailable(failed.Id, failure, true);
        var firstHealthy = await fixture.ResolveAsync("9.1");
        fixture.SetUnavailable(failed.Id, failure, false);

        // Act
        var recovered = await fixture.ResolveAsync("7.1");
        var repeatedHealthy = await fixture.ResolveAsync("9.1");

        // Assert
        Assert.NotNull(firstHealthy);
        Assert.NotNull(recovered);
        Assert.NotNull(repeatedHealthy);
        Assert.Equal(healthy.Id, firstHealthy.PhysicalDevice.Snapshot.Id);
        Assert.Equal(failed.Id, recovered.PhysicalDevice.Snapshot.Id);
        Assert.Equal(healthy.Id, repeatedHealthy.PhysicalDevice.Snapshot.Id);
        Assert.Equal(2, fixture.RefreshCount);
        Assert.Equal(2, (await fixture.Resolver.GetVirtualLineupAsync(fixture.VirtualDevice.Id, TestContext.Current.CancellationToken)).Count);
    }

    /// <summary>Verifies cancellation and unexpected errors invalidate an older cached configuration after the catalog has changed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveVirtualAsync_InterruptedReplacement_DoesNotReuseOldInitialization(bool cancel)
    {
        // Arrange
        using var fixture = new Fixture();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = fixture.AddPhysical("7.1");
        var replacement = fixture.AddPhysical("9.1");
        var original = fixture.Configure(first);
        await fixture.ResolveAsync("7.1");
        fixture.Configure(replacement);
        fixture.BeforeChannelRefresh = (id, token) =>
        {
            Assert.Equal(replacement.Id, id);
            if (cancel)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            throw new NotSupportedException("Synthetic unexpected lineup failure.");
        };
        var exception = await Record.ExceptionAsync(() => fixture.ResolveAsync("9.1", cancellation.Token));
        fixture.BeforeChannelRefresh = null;
        fixture.Settings.Streaming = original;

        // Act
        var recovered = await fixture.ResolveAsync("7.1").WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        if (cancel)
        {
            Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(exception, exactMatch: false).CancellationToken);
        }
        else
        {
            Assert.IsType<NotSupportedException>(exception);
        }
        Assert.NotNull(recovered);
        Assert.Equal(first.Id, recovered.PhysicalDevice.Snapshot.Id);
        Assert.Equal(3, fixture.RefreshCount);
    }

    /// <summary>Verifies concurrent successful requests share initialization and subsequent requests do not refresh again.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_ConcurrentSuccess_InitializesOnce()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Configure(fixture.AddPhysical("7.1"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeRefresh = async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };

        // Act
        var first = fixture.ResolveAsync("7.1");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = fixture.ResolveAsync("7.1");
        release.SetResult();
        var routes = await Task.WhenAll(first, second);
        await fixture.ResolveAsync("7.1");

        // Assert
        Assert.All(routes, route => Assert.NotNull(route));
        Assert.Equal(1, fixture.RefreshCount);
        Assert.Equal(1, Assert.Single(fixture.ActivationCounts).Value);
        Assert.Equal(1, Assert.Single(fixture.LineupCounts).Value);
    }

    /// <summary>Verifies a successfully committed empty lineup remains cached instead of treating every missing channel as initialization failure.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_SuccessfulEmptyLineup_DoesNotRetry()
    {
        // Arrange
        using var fixture = new Fixture();
        var device = fixture.AddPhysical("7.1");
        fixture.EmptyLineups.Add(device.Id);
        fixture.Configure(device);

        // Act
        await Assert.ThrowsAsync<KeyNotFoundException>(() => fixture.ResolveAsync("7.1"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => fixture.ResolveAsync("7.1"));

        // Assert
        Assert.Equal(1, fixture.RefreshCount);
        Assert.Equal(1, fixture.LineupCounts[device.Id]);
        Assert.Empty(await fixture.Store.ReadActiveAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Verifies known healthy routes do not wait behind a stalled sibling retry, including another caller holding the initialization gate.</summary>
    [Theory]
    [InlineData("activation", false)]
    [InlineData("lineup", false)]
    [InlineData("activation", true)]
    [InlineData("lineup", true)]
    public async Task ResolveVirtualAsync_StalledSiblingRetry_ServesCommittedHealthyRoute(string failure, bool concurrentRetry)
    {
        // Arrange
        using var fixture = new Fixture();
        using var retryCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var healthyCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var failed = fixture.AddPhysical("7.1");
        var healthy = fixture.AddPhysical("9.1");
        var configuration = fixture.Configure(failed, healthy);
        fixture.SetUnavailable(failed.Id, failure, true);
        await fixture.Lineups.RefreshAsync(configuration, TestContext.Current.CancellationToken);
        var original = fixture.Catalog.GetRequired(healthy.Id);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeRefresh = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        Task<ResolvedStreamingRoute?>? retry = null;
        if (concurrentRetry)
        {
            retry = fixture.ResolveAsync("7.1", retryCancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        try
        {
            // Act
            var route = await fixture.ResolveAsync("9.1", healthyCancellation.Token).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            var repeated = await fixture.ResolveAsync("9.1", healthyCancellation.Token).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            // Assert
            Assert.NotNull(route);
            Assert.NotNull(repeated);
            Assert.Same(original, route.PhysicalDevice);
            Assert.Same(original, repeated.PhysicalDevice);
            Assert.Equal(concurrentRetry ? 1 : 0, fixture.RefreshCount);
            Assert.Equal(1, fixture.ActivationCounts[healthy.Id]);
            Assert.False(healthyCancellation.IsCancellationRequested);
        }
        finally
        {
            await healthyCancellation.CancelAsync();
            await retryCancellation.CancelAsync();
            if (retry is not null)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
            }
        }
    }

    /// <summary>Verifies display-only edits apply without replacing the physical runtime or its stream identity.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_RenamedPhysicalDefinition_PreservesRuntime()
    {
        // Arrange
        using var fixture = new Fixture();
        var device = fixture.AddPhysical("7.1");
        fixture.Configure(device);
        var original = await fixture.ResolveAsync("7.1");
        fixture.Configure(device with { Name = "Replacement" });

        // Act
        var replacement = await fixture.ResolveAsync("7.1");

        // Assert
        Assert.NotNull(original);
        Assert.NotNull(replacement);
        Assert.Same(original.PhysicalDevice, replacement.PhysicalDevice);
        Assert.Same(replacement.PhysicalDevice, replacement.Acquisition.Runtime);
        Assert.Equal(original.Acquisition, replacement.Acquisition);
        Assert.Equal(2, fixture.RefreshCount);
    }

    /// <summary>Verifies a capacity pressure policy edit reaches new routes without refreshing or replacing the physical runtime.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_CapacityPressurePolicyEdit_ReachesRouteWithoutReplacingRuntime()
    {
        // Arrange
        using var fixture = new Fixture();
        var configuration = fixture.Configure(fixture.AddPhysical("7.1"));
        var original = await fixture.ResolveAsync("7.1");
        fixture.Settings.Streaming = configuration with { CapacityPressurePolicy = CapacityPressurePolicy.PreferAvailableCapacity };

        // Act
        var replacement = await fixture.ResolveAsync("7.1");

        // Assert
        Assert.NotNull(original);
        Assert.NotNull(replacement);
        Assert.Equal(CapacityPressurePolicy.PreferSourcePriority, original.CapacityPressurePolicy);
        Assert.Equal(CapacityPressurePolicy.PreferAvailableCapacity, replacement.CapacityPressurePolicy);
        Assert.Same(original.PhysicalDevice, replacement.PhysicalDevice);
        Assert.Equal(1, fixture.RefreshCount);
    }

    /// <summary>Verifies the healthy fast path does not bypass topology validation after a nonphysical configuration edit.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_InvalidReplacement_RejectsCommittedRoute()
    {
        // Arrange
        using var fixture = new Fixture();
        var configuration = fixture.Configure(fixture.AddPhysical("7.1"));
        await fixture.ResolveAsync("7.1");
        fixture.Settings.Streaming = configuration with { KeepWarmPeriodSeconds = 301 };

        // Act
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ResolveAsync("7.1"));

        // Assert
        Assert.Contains("Keep-warm", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.RefreshCount);
    }

    /// <summary>Verifies an active runtime with no committed channel still refreshes its lineup instead of caching incomplete initialization.</summary>
    [Fact]
    public async Task ResolveVirtualAsync_ActiveWithoutCommittedLineup_RefreshesChannels()
    {
        // Arrange
        using var fixture = new Fixture();
        var device = fixture.AddPhysical("7.1");
        var configuration = fixture.Configure(device);
        await fixture.Catalog.ApplyAsync(configuration, TestContext.Current.CancellationToken);
        var original = fixture.Catalog.GetRequired(device.Id);

        // Act
        var route = await fixture.ResolveAsync("7.1");

        // Assert
        Assert.NotNull(route);
        Assert.Same(original, route.PhysicalDevice);
        Assert.Equal(1, fixture.RefreshCount);
        Assert.Equal(1, fixture.LineupCounts[device.Id]);
    }

    /// <summary>Verifies saved priority and formatted settings clones do not replace initialized runtimes before Watch resolves diagnostic source URIs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveVirtualAsync_PriorityReloadAndStatusPolling_PreservesInitializedChannels(bool reorder)
    {
        // Arrange
        using var fixture = new Fixture(requireInitializedDiagnostic: true);
        var first = fixture.AddPhysical("7.1");
        var second = fixture.AddPhysical("7.1");
        var adapter = new AdapterConfiguration("route-test", JsonSerializer.SerializeToElement(new { address = "original", profile = "default" }));
        var configuration = fixture.Configure(first with { Adapter = adapter }, second with { Adapter = adapter });
        await fixture.ResolveAsync("7.1");
        var original = fixture.Catalog.Devices.ToDictionary(device => device.Snapshot.Id);
        var reformatted = new AdapterConfiguration("route-test",
            JsonSerializer.SerializeToElement(new { profile = "default", address = "original" }, new JsonSerializerOptions { WriteIndented = true }));
        fixture.Settings.Streaming = configuration with
        {
            PhysicalDevices = configuration.PhysicalDevices.Select(device => device with
            {
                Order = reorder ? 1 - device.Order : device.Order,
                Adapter = reformatted
            }).ToArray()
        };
        await new PhysicalDeviceStatusService(fixture.Catalog).RefreshAsync(fixture.Settings.Streaming, TestContext.Current.CancellationToken);

        // Act
        var route = await fixture.ResolveAsync("7.1");

        // Assert
        Assert.NotNull(route);
        var preferred = reorder ? second.Id : first.Id;
        Assert.Equal(preferred, route.SourceChannelId.PhysicalDeviceId);
        Assert.Same(original[preferred], route.PhysicalDevice);
        Assert.Equal(new Uri($"https://source.example/{preferred.Value:D}/7.1"), route.DiagnosticUri);
        Assert.Equal(1, fixture.RefreshCount);
        Assert.All(fixture.ActivationCounts.Values, count => Assert.Equal(1, count));
        Assert.All(fixture.LineupCounts.Values, count => Assert.Equal(1, count));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("lineup-route-recovery-");
        private readonly Dictionary<PhysicalDeviceId, string> _channels = [];
        private readonly HashSet<PhysicalDeviceId> _activationFailures = [];
        private readonly HashSet<PhysicalDeviceId> _lineupFailures = [];

        /// <summary>Initializes the fixture.</summary>
        internal Fixture(bool requireInitializedDiagnostic = false, bool compositions = false)
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory.FullName, "topology.db"), Pooling = false }.ToString();
            Store = new StreamingTopologyStore(new ContextFactory(new DbContextOptionsBuilder<EpgDbContext>().UseSqlite(connectionString).Options));
            var driver = Substitute.For<IPhysicalTunerDriver>();
            driver.Kind.Returns("route-test");
            driver.Validate(Arg.Any<AdapterConfiguration>()).Returns([]);
            driver.CreateAsync(Arg.Any<PhysicalDeviceId>(), Arg.Any<string>(), Arg.Any<AdapterConfiguration>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var id = call.Arg<PhysicalDeviceId>();
                ActivationCounts.AddOrUpdate(id, 1, static (_, count) => count + 1);
                if (_activationFailures.Contains(id))
                {
                    return ValueTask.FromException<IPhysicalTunerDevice>(new IOException("Synthetic activation failure."));
                }
                var device = compositions
                    ? Substitute.For<IPhysicalTunerDevice, IPhysicalStreamCompositionCapability>()
                    : requireInitializedDiagnostic
                    ? Substitute.For<IPhysicalTunerDevice, IPhysicalStreamDiagnosticCapability>()
                    : Substitute.For<IPhysicalTunerDevice>();
                var initialized = false;
                device.Snapshot.Returns(new PhysicalDeviceSnapshot { Id = id, Name = call.Arg<string>(), Kind = "route-test", Capacity = new PhysicalTunerCapacity(1) });
                if (device is IPhysicalStreamCompositionCapability capability)
                {
                    capability.ResolveCompositionAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>())
                        .Returns(call => Composition?.Invoke(call.Arg<PhysicalStreamRequest>()) ?? Task.FromResult<PhysicalStreamComposition?>(null));
                }
                if (device is IPhysicalStreamDiagnosticCapability diagnostic)
                {
                    diagnostic.CreateDiagnosticUri(Arg.Any<string>()).Returns(call =>
                        initialized ? new Uri($"https://source.example/{id.Value:D}/{call.Arg<string>()}") : throw new KeyNotFoundException("The source channel is not active."));
                }
                device.RefreshLineupAsync(Arg.Any<CancellationToken>()).Returns(refresh =>
                {
                    LineupCounts.AddOrUpdate(id, 1, static (_, count) => count + 1);
                    BeforeChannelRefresh?.Invoke(id, refresh.Arg<CancellationToken>());
                    if (_lineupFailures.Contains(id))
                    {
                        return Task.FromException<IReadOnlyList<PhysicalSourceChannel>>(new IOException("Synthetic lineup failure."));
                    }
                    initialized = true;
                    return Task.FromResult<IReadOnlyList<PhysicalSourceChannel>>(EmptyLineups.Contains(id)
                        ? []
                        : [new PhysicalSourceChannel { Id = new SourceChannelId(id, _channels[id]), ProviderNumber = _channels[id], ProviderName = $"Channel {_channels[id]}" }]);
                });
                return ValueTask.FromResult(device);
            });
            Catalog = new PhysicalDeviceCatalog(new StreamingAdapterRegistry([driver], [], []));
            var lineups = new PhysicalLineupService(Catalog, Store);
            Lineups = lineups;
            var trackedLineups = Substitute.For<IPhysicalLineupService>();
            trackedLineups.RefreshAsync(Arg.Any<StreamingConfiguration>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                RefreshCount++;
                if (BeforeRefresh is not null)
                {
                    await BeforeRefresh(call.Arg<CancellationToken>());
                }
                return await lineups.RefreshAsync(call.Arg<StreamingConfiguration>(), call.Arg<CancellationToken>());
            });
            var settings = Substitute.For<ILineupSettingsService>();
            settings.Settings.Returns(Settings);
            Resolver = new StreamingRouteResolver(settings, Catalog, trackedLineups, Store);
        }

        /// <summary>Gets the settings.</summary>
        internal LineupSettings Settings { get; } = new();

        /// <summary>Gets the virtual device.</summary>
        internal VirtualDeviceDefinition VirtualDevice { get; } = new()
        {
            Id = VirtualDeviceId.New(),
            Name = "Recovery output",
            Adapter = new AdapterConfiguration("route-output", JsonSerializer.SerializeToElement(new { }))
        };

        /// <summary>Gets the store.</summary>
        internal StreamingTopologyStore Store { get; }

        /// <summary>Gets the catalog.</summary>
        internal PhysicalDeviceCatalog Catalog { get; }

        /// <summary>Gets the resolver.</summary>
        internal StreamingRouteResolver Resolver { get; }

        /// <summary>Gets the real lineup service for activation outside the resolver.</summary>
        internal PhysicalLineupService Lineups { get; }

        /// <summary>Gets the activation counts.</summary>
        internal System.Collections.Concurrent.ConcurrentDictionary<PhysicalDeviceId, int> ActivationCounts { get; } = new();

        /// <summary>Gets the lineup counts.</summary>
        internal System.Collections.Concurrent.ConcurrentDictionary<PhysicalDeviceId, int> LineupCounts { get; } = new();

        /// <summary>Gets the empty lineups.</summary>
        internal HashSet<PhysicalDeviceId> EmptyLineups { get; } = [];

        /// <summary>Gets or sets the before channel refresh.</summary>
        internal Action<PhysicalDeviceId, CancellationToken>? BeforeChannelRefresh { get; set; }

        /// <summary>Gets or sets the before refresh.</summary>
        internal Func<CancellationToken, Task>? BeforeRefresh { get; set; }

        /// <summary>Gets or sets the controlled authoritative composition lookup.</summary>
        internal Func<PhysicalStreamRequest, Task<PhysicalStreamComposition?>>? Composition { get; set; }

        /// <summary>Gets or sets the refresh count.</summary>
        internal int RefreshCount { get; private set; }

        /// <summary>Adds physical.</summary>
        /// <param name="number">The number value.</param>
        /// <returns>The operation's result.</returns>
        internal PhysicalDeviceDefinition AddPhysical(string number)
        {
            var definition = new PhysicalDeviceDefinition
            {
                Id = PhysicalDeviceId.New(),
                Name = $"Source {number}",
                Order = _channels.Count,
                Adapter = new AdapterConfiguration("route-test", JsonSerializer.SerializeToElement(new { }))
            };
            _channels.Add(definition.Id, number);
            return definition;
        }

        /// <summary>Executes configure.</summary>
        /// <param name="devices">The devices value.</param>
        /// <returns>The operation's result.</returns>
        internal StreamingConfiguration Configure(params PhysicalDeviceDefinition[] devices) =>
            Settings.Streaming = new StreamingConfiguration { PhysicalDevices = devices, VirtualDevices = [VirtualDevice] };

        /// <summary>Sets unavailable.</summary>
        /// <param name="id">The ID value.</param>
        /// <param name="stage">The stage value.</param>
        /// <param name="unavailable">The unavailable value.</param>
        internal void SetUnavailable(PhysicalDeviceId id, string stage, bool unavailable)
        {
            var failures = stage == "activation" ? _activationFailures : _lineupFailures;
            if (unavailable)
            {
                failures.Add(id);
            }
            else
            {
                failures.Remove(id);
            }
        }

        /// <summary>Resolves the fixture asynchronously.</summary>
        /// <param name="channel">The channel value.</param>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>The operation's result.</returns>
        internal Task<ResolvedStreamingRoute?> ResolveAsync(string channel, CancellationToken? cancellationToken = null) =>
            Resolver.ResolveVirtualAsync(VirtualDevice.Id, channel, cancellationToken ?? TestContext.Current.CancellationToken);

        /// <inheritdoc />
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class ContextFactory(DbContextOptions<EpgDbContext> options) : IDbContextFactory<EpgDbContext>
    {
        /// <summary>Creates db context.</summary>
        /// <returns>The operation's result.</returns>
        public EpgDbContext CreateDbContext() => new(options);
    }
}
