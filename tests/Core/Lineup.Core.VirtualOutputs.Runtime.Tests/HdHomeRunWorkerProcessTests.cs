using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Common.Guides;
using Lineup.Core.Guides;
using Lineup.Core.Settings;
using Lineup.Core.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Plugin.SiliconDust.HDHomeRun.VirtualTuner;
using Lineup.Plugin.LineupLink.Protocol;
using Lineup.Plugin.LineupLink.Virtual;
using Lineup.Plugin.M3U;
using Lineup.Core.VirtualOutputs.Protocol;
using Lineup.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Lineup.Core.VirtualOutputs.Runtime.Tests;

/// <summary>Verifies real HDHomeRun capacity and connection admission shared with a dedicated Lineup Link worker.</summary>
public sealed class HdHomeRunWorkerProcessTests
{
    /// <summary>A dedicated HDHomeRun listener distinguishes source errors from unavailability and invalid requests through the actual broker.</summary>
    [Theory]
    [InlineData(PhysicalStreamFailureCategory.Error, HttpStatusCode.BadGateway)]
    [InlineData(PhysicalStreamFailureCategory.Unavailable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(PhysicalStreamFailureCategory.InvalidInput, HttpStatusCode.BadRequest)]
    public async Task Stream_AcquisitionFailure_PreservesHttpStatusAndSafeError(PhysicalStreamFailureCategory category, HttpStatusCode expectedStatus)
    {
        // Arrange
        await using var harness = await Harness.StartAsync(null, false);
        var physicalId = harness.Settings.Streaming.PhysicalDevices[0].Id;
        var failure = StreamAcquisitionException.Create(
        [
            new StreamAcquisitionCandidateFailure
            {
                DeviceId = physicalId,
                ChannelId = new(physicalId, "2.1"),
                Category = category,
                Code = "test_source_failure",
                Message = "Safe source failure.",
                Retryable = category == PhysicalStreamFailureCategory.Unavailable
            }
        ], [new IOException("Sensitive source diagnostic.")]);
        harness.Streams.OpenAsync(harness.DeviceId, "2.1", Arg.Any<CancellationToken>()).Returns(Task.FromException<VirtualMpegTsOutput>(failure));

        // Act
        using var response = await harness.Client.GetAsync("/auto/v2.1", TestContext.Current.CancellationToken);
        var content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var error = JsonDocument.Parse(content);

        // Assert
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(failure.Message, error.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain("Sensitive source diagnostic.", content, StringComparison.Ordinal);
        Assert.Empty(harness.ActiveStreams.GetActiveStreams());
        Assert.False(harness.HasExited);
    }

    /// <summary>A real dedicated M3U worker links streams to its public binding and relays MPEG-TS through the actual broker.</summary>
    [Fact]
    public async Task M3u_PlaylistAndStream_UseDedicatedBindingAndBroker()
    {
        // Arrange
        await using var harness = await Harness.StartAsync(null, false, m3u: true);
        var media = new MediaProbeResult([], null);
        harness.Streams.OpenAsync(harness.DeviceId, "2.1", Arg.Any<CancellationToken>()).Returns(_ =>
            new VirtualMpegTsOutput(new MemoryStream([0x47, 1, 2]), media, media, new VirtualTranscodeProfile(), new ActiveStreamFlowContext { VirtualDeviceId = harness.DeviceId }));

        // Act
        var playlist = await harness.Client.GetStringAsync("/playlist.m3u", TestContext.Current.CancellationToken);
        var lines = playlist.Split('\n');
        using var stream = await harness.Client.GetAsync(new Uri(lines[2]).PathAndQuery, TestContext.Current.CancellationToken);
        var bytes = await stream.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.StartsWith($"#EXTM3U url-tvg=\"{Harness.GuideUrl}\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("tvg-id=\"lineup.channel.2.1\"", lines[1], StringComparison.Ordinal);
        Assert.Equal($"{harness.Client.BaseAddress!.AbsoluteUri}stream/2.1", lines[2]);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.Equal("video/mp2t", stream.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 0x47, 1, 2 }, bytes);
        Assert.False(harness.HasExited);
    }

    /// <summary>A real dedicated Link worker publishes complete cached tuner observations with subscription isolation and no hardware or target access.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LineupLink_Manifest_ReturnsSubscribedCachedTunerStatus(bool selected)
    {
        // Arrange
        await using var harness = await Harness.StartAsync(null, selected, lineupLink: true, exposeUpstreamStatus: true);
        harness.SetCapacities(4, 2);
        var observedAt = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var statuses = harness.Settings.Streaming.PhysicalDevices.Select((definition, index) =>
        {
            var device = new PhysicalDeviceSnapshot { Id = definition.Id, Name = definition.Name, Kind = "test", Capacity = new PhysicalTunerCapacity(index == 0 ? 4 : 2) };
            return new PhysicalDeviceRuntimeStatus
            {
                Device = device,
                StatusObservedAtUtc = observedAt,
                Status = new PhysicalDeviceStatusSnapshot
                {
                    Device = device,
                    Receivers = Enumerable.Range(0, index == 0 ? 4 : 2).Select(receiver => new PhysicalReceiverStatus
                    {
                        Index = receiver,
                        IsActive = true,
                        IsStreaming = true,
                        HasLock = true,
                        SignalStrength = 98,
                        SignalQuality = 87,
                        SymbolQuality = 100,
                        VirtualChannel = $"2.{receiver + 1}",
                        Target = "udp://192.0.2.1:5000"
                    }).ToArray()
                }
            };
        }).ToArray();
        harness.DeviceStatuses.Devices.Returns(statuses);

        // Act
        using var response = await harness.Client.GetAsync(LineupLinkProtocol.ManifestPath(harness.DeviceId.Value), TestContext.Current.CancellationToken);
        var manifest = Assert.IsType<LineupLinkManifest>(await response.Content.ReadFromJsonAsync<LineupLinkManifest>(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(selected ? 4 : 6, manifest.TunerCount);
        var upstream = Assert.IsAssignableFrom<IReadOnlyList<UpstreamPhysicalDeviceStatus>>(manifest.UpstreamDevices);
        Assert.Equal(selected ? 1 : 2, upstream.Count);
        Assert.Equal(statuses[0].Device.Id.Value, upstream[0].DeviceId);
        Assert.Equal(observedAt, upstream[0].ObservedAtUtc);
        Assert.Equal(4, upstream[0].Receivers.Count);
        Assert.All(upstream[0].Receivers, receiver =>
        {
            Assert.True(receiver.IsStreaming);
            Assert.Equal(98, receiver.SignalStrength);
            Assert.Equal(87, receiver.SignalQuality);
            Assert.Equal(100, receiver.SymbolQuality);
            Assert.Null(receiver.Target);
        });
        Assert.All(harness.DeviceStatuses.ReceivedCalls(), call => Assert.Equal("get_Devices", call.GetMethodInfo().Name));
        Assert.False(harness.HasExited);
    }

    /// <summary>A real worker with default-off inventory still publishes only its authenticated client's source signal through IPC.</summary>
    [Fact]
    public async Task LineupLink_DefaultManifest_OnlyPublishesOwnedStreamSignal()
    {
        // Arrange
        await using var harness = await Harness.StartAsync(null, false, lineupLink: true);
        harness.SetCapacities(4);
        var definition = harness.Settings.Streaming.PhysicalDevices[0];
        var device = new PhysicalDeviceSnapshot { Id = definition.Id, Name = definition.Name, Kind = "test", Capacity = new PhysicalTunerCapacity(4) };
        var source = new SourceChannelId(device.Id, "4.1");
        harness.DeviceStatuses.Devices.Returns([new PhysicalDeviceRuntimeStatus
        {
            Device = device,
            StatusObservedAtUtc = DateTimeOffset.UtcNow,
            Status = new PhysicalDeviceStatusSnapshot
            {
                Device = device,
                Receivers = [new PhysicalReceiverStatus { Index = 3, SourceChannelId = source, IsStreaming = true, HasLock = true, SignalStrength = 99 }]
            }
        }]);
        var configuration = harness.Settings.Streaming.VirtualDevices.Single().Adapter.Configuration.Deserialize<LineupLinkVirtualConfiguration>()!;
        var stream = new ActiveStreamSnapshot(Guid.NewGuid().ToString("D"), "2.1", HostedStreamFormat.MpegTs, DateTime.UtcNow, null, [])
        {
            AuthenticatedClientId = Assert.Single(configuration.AccessGrants).Id.ToString("D"),
            Flow = new ActiveStreamFlowContext { VirtualDeviceId = harness.DeviceId, PhysicalDeviceId = device.Id, SourceChannelId = source }
        };
        harness.ActiveStreams.Register(stream);
        harness.ActiveStreams.Register(stream with { SessionId = Guid.NewGuid().ToString("D"), AuthenticatedClientId = Guid.NewGuid().ToString("D") });
        harness.ActiveStreams.Register(stream with { SessionId = Guid.NewGuid().ToString("D"), Flow = stream.Flow with { VirtualDeviceId = VirtualDeviceId.New() } });

        // Act
        using var response = await harness.Client.GetAsync(LineupLinkProtocol.ManifestPath(harness.DeviceId.Value), TestContext.Current.CancellationToken);
        var manifest = Assert.IsType<LineupLinkManifest>(await response.Content.ReadFromJsonAsync<LineupLinkManifest>(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(manifest.UpstreamDevices);
        var signal = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<StreamSignalStatus>>(manifest.StreamSignals));
        Assert.Equal(Guid.Parse(stream.SessionId), signal.StreamSessionId);
        Assert.Equal(99, signal.SignalStrength);
        Assert.True(signal.HasLock);
    }

    /// <summary>Verifies blocked redirected output drains do not occupy broker thread-pool workers.</summary>
    [Fact]
    public async Task OutputCapture_BlockedRead_DoesNotOccupyThreadPool()
    {
        // Arrange
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new BlockingOutputReader(entered, release);
        var output = TestProcessSupport.DrainOutputAsync(reader);
        try
        {
            // Act
            var usesThreadPool = await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            // Assert
            Assert.False(usesThreadPool);
            Assert.False(output.IsCompleted);
        }
        finally
        {
            release.Set();
            await output.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        Assert.Equal("worker output", await output);
    }

    /// <summary>A real dedicated Lineup Link endpoint reports guide capacity explicitly and remains usable for a corrected snapshot.</summary>
    [Fact]
    public async Task LineupLink_GuideEnvelope_ReturnsStructuredFailureAndRecovers()
    {
        // Arrange
        await using var harness = await Harness.StartAsync(null, false, lineupLink: true);
        var channel = new VirtualGuideChannel { ChannelId = new(harness.DeviceId, Guid.NewGuid()), Number = "1", Name = "Example", Programs = [] };
        var snapshot = new VirtualGuideSnapshot
        {
            VirtualDeviceId = harness.DeviceId,
            Generation = new(DateTimeOffset.UtcNow, "coherent-guide"),
            Channels = Enumerable.Repeat(channel, GuideTransfer.MaximumChannels + 1).ToArray()
        };
        harness.Guides.BuildSnapshotAsync(harness.DeviceId, Arg.Any<CancellationToken>()).Returns(_ => snapshot);
        var path = LineupLinkProtocol.GuidePath(harness.DeviceId.Value);

        // Act
        using var rejected = await harness.Client.GetAsync(path, TestContext.Current.CancellationToken);
        var error = await rejected.Content.ReadFromJsonAsync<LineupLinkError>(TestContext.Current.CancellationToken);
        snapshot = snapshot with { Channels = [channel] };
        using var recovered = await harness.Client.GetAsync(path, TestContext.Current.CancellationToken);
        var guide = await recovered.Content.ReadFromJsonAsync<LineupLinkGuide>(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Equal("guide_limit", Assert.IsType<LineupLinkError>(error).Code);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal("1", Assert.Single(Assert.IsType<LineupLinkGuide>(guide).Channels).Key);
        Assert.False(harness.HasExited);
    }

    /// <summary>Verifies different production workers share admission, preserve authentication and return capacity after a process crash.</summary>
    [Fact]
    public async Task Admission_LineupLinkAndHdHomeRunProcesses_ShareBudgetAndRecoverAfterCrash()
    {
        // Arrange
        var settings = Substitute.For<ILineupSettingsService>();
        settings.Settings.Returns(new LineupSettings { Streaming = new StreamingConfiguration { MaximumPluginConnections = 1 } });
        var budget = new PluginConnectionBudget(settings);
        await using var hdHomeRun = await Harness.StartAsync(null, false, budget: budget);
        await using var lineupLink = await Harness.StartAsync(null, false, lineupLink: true, budget: budget);
        using var recovery = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = hdHomeRun.Client.BaseAddress };
        var manifestPath = $"{LineupLinkProtocol.DevicePath(lineupLink.DeviceId.Value)}/manifest";

        // Act
        using var unauthenticatedRequest = new HttpRequestMessage(HttpMethod.Get, manifestPath);
        unauthenticatedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-test-token");
        using var unauthenticated = await lineupLink.Client.SendAsync(unauthenticatedRequest, TestContext.Current.CancellationToken);
        using var refused = await lineupLink.Client.GetAsync(manifestPath, TestContext.Current.CancellationToken);
        hdHomeRun.Client.Dispose();
        await WaitForConnectionsAsync(budget, 0);
        using var admitted = await lineupLink.Client.GetAsync(manifestPath, TestContext.Current.CancellationToken);
        using var otherRefused = await recovery.GetAsync("/discover.json", TestContext.Current.CancellationToken);
        lineupLink.KillWorker();
        await WaitForConnectionsAsync(budget, 0);
        using var recovered = await recovery.GetAsync("/discover.json", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("resource_limit", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, otherRefused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(1, budget.GetSnapshot().ActiveConnections);
        Assert.Equal(1, budget.GetSnapshot().WorkerConnections[hdHomeRun.DeviceId]);
        Assert.False(hdHomeRun.HasExited);
    }

    /// <summary>Verifies physical capacity changes reach HTTP discovery without replacing the virtual device or restarting its worker.</summary>
    [Theory]
    [InlineData(null, false, 6, 255)]
    [InlineData(5, false, 5, 5)]
    [InlineData(null, true, 4, 255)]
    public async Task Discover_PhysicalCapacityChanges_UpdatesWithoutWorkerRestart(int? cap, bool selected, int expectedGrowth, int expectedMaximum)
    {
        // Arrange
        await using var harness = await Harness.StartAsync(cap, selected);
        using var initial = await harness.DiscoverAsync();
        var processId = harness.ProcessId;
        var virtualDevice = Assert.Single(harness.Settings.Streaming.VirtualDevices);

        // Act
        harness.SetCapacities(4, 2);
        using var increased = await harness.DiscoverAsync();
        harness.SetCapacities();
        using var removed = await harness.DiscoverAsync();
        harness.SetCapacities(300, null);
        using var maximum = await harness.DiscoverAsync();
        harness.SetCapacities(null, null);
        using var unbounded = await harness.DiscoverAsync();

        // Assert
        Assert.Equal(2, initial.RootElement.GetProperty("TunerCount").GetInt32());
        Assert.Equal(expectedGrowth, increased.RootElement.GetProperty("TunerCount").GetInt32());
        Assert.Equal(0, removed.RootElement.GetProperty("TunerCount").GetInt32());
        Assert.Equal(expectedMaximum, maximum.RootElement.GetProperty("TunerCount").GetInt32());
        Assert.Equal(0, unbounded.RootElement.GetProperty("TunerCount").GetInt32());
        Assert.Same(virtualDevice, Assert.Single(harness.Settings.Streaming.VirtualDevices));
        Assert.Equal(processId, harness.ProcessId);
        Assert.False(harness.HasExited);
        foreach (var response in new[] { increased, removed, maximum, unbounded })
        {
            foreach (var property in new[] { "FriendlyName", "DeviceID", "DeviceAuth", "BaseURL", "LineupURL" })
            {
                Assert.Equal(initial.RootElement.GetProperty(property).GetString(), response.RootElement.GetProperty(property).GetString());
            }
        }
        Assert.Equal("Aggregate", initial.RootElement.GetProperty("FriendlyName").GetString());
        Assert.Equal(harness.Client.BaseAddress!.AbsoluteUri.TrimEnd('/'), initial.RootElement.GetProperty("BaseURL").GetString());
    }

    /// <summary>Verifies an unavailable current manifest is not disguised as a successful cached discovery response and can recover.</summary>
    [Fact]
    public async Task Discover_ManifestUnavailable_FailsThenRecoversWithoutRestart()
    {
        // Arrange
        await using var harness = await Harness.StartAsync(null, false);
        using var initial = await harness.DiscoverAsync();
        var device = Assert.Single(harness.Settings.Streaming.VirtualDevices);
        var processId = harness.ProcessId;

        // Act
        harness.Settings.Streaming = harness.Settings.Streaming with { VirtualDevices = [device with { Enabled = false }] };
        using var unavailable = await harness.Client.GetAsync("/discover.json", TestContext.Current.CancellationToken);
        harness.Settings.Streaming = harness.Settings.Streaming with { VirtualDevices = [device] };
        harness.SetCapacities(4);
        using var recovered = await harness.DiscoverAsync();

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, unavailable.StatusCode);
        Assert.Equal(4, recovered.RootElement.GetProperty("TunerCount").GetInt32());
        Assert.Equal(processId, harness.ProcessId);
        Assert.False(harness.HasExited);
    }

    private sealed class BlockingOutputReader(TaskCompletionSource<bool> entered, ManualResetEventSlim release) : TextReader
    {
        private bool _finished;

        /// <inheritdoc />
        public override int Read(char[] buffer, int index, int count)
        {
            if (_finished) return 0;
            entered.TrySetResult(Thread.CurrentThread.IsThreadPoolThread);
            release.Wait();
            const string text = "worker output";
            text.CopyTo(0, buffer, index, text.Length);
            _finished = true;
            return text.Length;
        }
    }

    private static async Task WaitForConnectionsAsync(IPluginConnectionBudget budget, int expected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (budget.GetSnapshot().ActiveConnections != expected)
        {
            await Task.Delay(10, deadline.Token);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly VirtualOutputSessionAuthority _authority = new();
        private readonly VirtualOutputRuntimeStatus _status = new();
        private readonly VirtualOutputIpcServer _server;
        private readonly VirtualOutputWorkerBootstrap _bootstrap;
        private readonly PhysicalDeviceId[] _physicalIds = [PhysicalDeviceId.New(), PhysicalDeviceId.New()];
        private IReadOnlyList<IPhysicalTunerDevice> _physicalDevices = [];
        private Process? _worker;
        private Task<string>? _output;
        private Task<string>? _error;
        private readonly string? _lineupLinkToken;
        private readonly bool _m3u;
        private string _lastReadiness = "No readiness request completed.";

        private Harness(int? cap, bool selected, bool lineupLink, IPluginConnectionBudget? budget, bool exposeUpstreamStatus, bool m3u)
        {
            _m3u = m3u;
            var endpoint = OperatingSystem.IsWindows()
                ? new VirtualOutputIpcEndpoint { Transport = VirtualOutputIpcTransport.NamedPipe, Address = $"lineup-hd-test-{Guid.NewGuid():N}" }
                : new VirtualOutputIpcEndpoint
                {
                    Transport = VirtualOutputIpcTransport.UnixDomainSocket,
                    Address = Path.Combine(Path.GetTempPath(), $"lineup-hd-test-{Guid.NewGuid():N}.sock")
                };
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            IVirtualTunerDriver driver = lineupLink ? new LineupLinkVirtualTunerDriver() : new HdHomeRunVirtualTunerDriver();
            var configuration = JsonSerializer.SerializeToElement(new HdHomeRunVirtualTunerConfiguration { TunerCountCap = cap });
            if (lineupLink)
            {
                var grant = LineupLinkAccessGrantManager.Create(
                    new LineupLinkVirtualConfiguration { RequireEncryption = false, ExposeUpstreamStatus = exposeUpstreamStatus }, "Worker test", null, DateTime.UtcNow);
                Assert.Empty(grant.Errors);
                _lineupLinkToken = Assert.IsType<string>(grant.GeneratedToken);
                configuration = JsonSerializer.SerializeToElement(grant.Configuration);
            }
            if (m3u)
            {
                driver = new M3uVirtualTunerDriver();
                configuration = JsonSerializer.SerializeToElement(new M3uOutputConfiguration { GuideUrl = GuideUrl });
                Routes.GetVirtualLineupAsync(Arg.Any<VirtualDeviceId>(), Arg.Any<CancellationToken>())
                    .Returns([new ResolvedVirtualChannel("2.1", "News", [])]);
            }
            var device = new VirtualDeviceDefinition
            {
                Id = VirtualDeviceId.New(),
                Name = "Aggregate",
                Adapter = new AdapterConfiguration(driver.Kind, configuration),
                Subscription = selected
                    ? new PhysicalDeviceSubscription { Mode = PhysicalDeviceSubscriptionMode.Selected, SelectedDeviceIds = new HashSet<PhysicalDeviceId> { _physicalIds[0] } }
                    : new PhysicalDeviceSubscription(),
                Hosting = new VirtualOutputHostingDefinition
                {
                    WorkerPolicyKey = "test",
                    Bindings =
                    [
                        new VirtualOutputBindingDefinition
                        {
                            Addresses = ["127.0.0.1"],
                            Port = port,
                            PublicBaseUri = $"http://127.0.0.1:{port}/",
                            SecurityPolicyKey = "test"
                        }
                    ]
                }
            };
            var policy = new VirtualOutputWorkerPolicyDefinition { Key = "test", Name = "Test" };
            Settings = new LineupSettings
            {
                Streaming = new StreamingConfiguration { VirtualDevices = [device], VirtualOutputWorkerPolicies = [policy] }
            };
            var settings = Substitute.For<ILineupSettingsService>();
            settings.Settings.Returns(Settings);
            var catalog = Substitute.For<IPhysicalDeviceCatalog>();
            catalog.Devices.Returns(_ => Volatile.Read(ref _physicalDevices));
            SetCapacities(2);
            var activeStreams = ActiveStreams;
            var broker = new VirtualOutputBroker(
                _authority, settings, new StreamingAdapterRegistry([], [driver], []), catalog, DeviceStatuses, Routes,
                Guides, Streams, activeStreams);
            _server = new VirtualOutputIpcServer(endpoint, _authority, broker, _status, settings, activeStreams,
                NullLogger<VirtualOutputIpcServer>.Instance, budget ?? new PluginConnectionBudget(settings));
            var capabilities = new HashSet<VirtualOutputCapability> { VirtualOutputCapability.ReadManifest, VirtualOutputCapability.ReportHealth, VirtualOutputCapability.AdmitConnection };
            capabilities.Add(VirtualOutputCapability.OpenStream);
            if (m3u)
            {
                capabilities.Add(VirtualOutputCapability.ReadLineup);
            }
            if (lineupLink)
            {
                capabilities.Add(VirtualOutputCapability.ReadGuide);
            }
            var ticket = _authority.CreateActivation(
                device.Id, driver.Kind, capabilities,
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            _bootstrap = new VirtualOutputWorkerBootstrap
            {
                Endpoint = endpoint,
                VirtualDevice = device,
                WorkerPolicy = policy,
                SecurityPolicies = [new VirtualOutputSecurityPolicyDefinition { Key = "test", Name = "Test", AllowedNetworks = ["127.0.0.0/8"] }],
                WorkerId = ticket.WorkerId,
                Generation = ticket.Generation,
                BootstrapToken = ticket.BootstrapToken,
                BootstrapExpiresUtc = ticket.ExpiresUtc
            };
            Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(10) };
        }

        /// <summary>Gets the current trusted-host settings.</summary>
        internal LineupSettings Settings { get; }

        /// <summary>Gets the guide URL configured for M3U output harnesses.</summary>
        internal const string GuideUrl = "http://guide.test/xmltv";

        /// <summary>Gets the virtual lineup supplied through the real authenticated broker.</summary>
        internal IStreamingRouteResolver Routes { get; } = Substitute.For<IStreamingRouteResolver>();

        /// <summary>Gets the guide projection supplied through the real authenticated broker.</summary>
        internal IGuideOrchestrator Guides { get; } = Substitute.For<IGuideOrchestrator>();

        /// <summary>Gets the source output service supplied through the actual authenticated broker.</summary>
        internal IVirtualMpegTsOutputService Streams { get; } = Substitute.For<IVirtualMpegTsOutputService>();

        /// <summary>Gets the cached source observations supplied to the actual broker.</summary>
        internal IPhysicalDeviceStatusService DeviceStatuses { get; } = Substitute.For<IPhysicalDeviceStatusService>();

        /// <summary>Gets the actual broker's active-stream registry.</summary>
        internal ActiveStreamRegistry ActiveStreams { get; } = new();

        /// <summary>Gets the worker's loopback HTTP client.</summary>
        internal HttpClient Client { get; }

        /// <summary>Gets the isolated worker's process identity.</summary>
        internal int ProcessId => _worker!.Id;

        /// <summary>Gets whether the isolated worker has exited.</summary>
        internal bool HasExited => _worker!.HasExited;

        /// <summary>Gets the assigned production virtual device.</summary>
        internal VirtualDeviceId DeviceId => _bootstrap.VirtualDevice.Id;

        /// <summary>Simulates a crash of this owned worker without closing its public client first.</summary>
        internal void KillWorker() => _worker!.Kill(entireProcessTree: true);

        /// <summary>Starts the actual worker and waits for its HTTP listener.</summary>
        internal static async Task<Harness> StartAsync(
            int? cap, bool selected, bool lineupLink = false, IPluginConnectionBudget? budget = null, bool exposeUpstreamStatus = false, bool m3u = false)
        {
            var harness = new Harness(cap, selected, lineupLink, budget, exposeUpstreamStatus, m3u);
            try
            {
                await harness._server.StartAsync(TestContext.Current.CancellationToken);
                var (executable, adapterKind) = GetWorker(lineupLink, m3u);
                var path = Path.Combine(AppContext.BaseDirectory, executable);
                var packageRoot = Environment.GetEnvironmentVariable("LINEUP_TEST_WORKER_PACKAGE_ROOT");
                if (!string.IsNullOrWhiteSpace(packageRoot))
                {
                    var catalog = new VirtualOutputWorkerCatalog(packageRoot);
                    var package = await catalog.ResolveAsync(adapterKind, TestContext.Current.CancellationToken);
                    path = Path.Combine(package.PackageRoot, package.Manifest.ExecutablePath);
                }
                var managedAssembly = string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase);
                var start = new ProcessStartInfo(managedAssembly ? "dotnet" : path)
                {
                    WorkingDirectory = Path.GetDirectoryName(path)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (managedAssembly)
                {
                    start.ArgumentList.Add(path);
                }
                harness._worker = Process.Start(start) ?? throw new InvalidOperationException($"Unable to start {executable}.");
                harness._output = TestProcessSupport.DrainOutputAsync(harness._worker.StandardOutput);
                harness._error = TestProcessSupport.DrainOutputAsync(harness._worker.StandardError);
                await harness._worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(harness._bootstrap, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                harness._worker.StandardInput.Close();
                await harness.WaitForReadyAsync();
                if (lineupLink)
                {
                    harness.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", harness._lineupLinkToken);
                }
                return harness;
            }
            catch (Exception exception)
            {
                var process = harness._worker;
                var processState = process is null ? "not started" : process.HasExited ? $"exited with code {process.ExitCode}" : $"running with PID {process.Id}";
                var snapshots = harness._status.GetSnapshots();
                var brokerState = snapshots.Count == 0 ? "not registered" : string.Join(", ", snapshots.Select(snapshot => snapshot.State));
                ThreadPool.GetAvailableThreads(out var availableWorkers, out var availableIo);
                var diagnostics = $"Process: {processState}. Readiness: {harness._lastReadiness}. " +
                    $"Broker state: {brokerState}. " +
                    $"Thread pool: {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} queued, {availableWorkers} workers and {availableIo} IO threads available.";
                await harness.DisposeAsync();
                if (exception is OperationCanceledException)
                {
                    throw;
                }
                var output = harness._output is null ? string.Empty : await harness._output;
                var error = harness._error is null ? string.Empty : await harness._error;
                throw new InvalidOperationException($"Virtual output worker startup failed. {diagnostics}{Environment.NewLine}STDOUT:{Environment.NewLine}{output}" +
                    $"{Environment.NewLine}STDERR:{Environment.NewLine}{error}", exception);
            }
        }

        /// <summary>Atomically replaces active physical snapshots without editing the virtual output.</summary>
        internal void SetCapacities(params int?[] capacities)
        {
            var devices = capacities.Select((capacity, index) =>
            {
                var device = Substitute.For<IPhysicalTunerDevice>();
                device.Snapshot.Returns(new PhysicalDeviceSnapshot { Id = _physicalIds[index], Kind = "test", Name = $"Physical {index}", Capacity = new PhysicalTunerCapacity(capacity) });
                return device;
            }).ToArray();
            Volatile.Write(ref _physicalDevices, devices);
            Settings.Streaming = Settings.Streaming with
            {
                PhysicalDevices = devices.Select((device, index) => new PhysicalDeviceDefinition
                {
                    Id = device.Snapshot.Id,
                    Name = device.Snapshot.Name,
                    Order = index,
                    Adapter = new AdapterConfiguration("test", JsonSerializer.SerializeToElement(new { }))
                }).ToArray()
            };
        }

        /// <summary>Reads an actual successful worker discovery response.</summary>
        internal async Task<JsonDocument> DiscoverAsync()
        {
            using var response = await Client.GetAsync("/discover.json", TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            return await JsonDocument.ParseAsync(content, cancellationToken: TestContext.Current.CancellationToken);
        }

        private static (string Executable, string AdapterKind) GetWorker(bool lineupLink, bool m3u)
        {
            if (m3u)
            {
                return ("Lineup.Plugin.M3U.VirtualOutputHost.dll", M3uVirtualTunerDriver.AdapterKind);
            }
            if (lineupLink)
            {
                return ("Lineup.Plugin.LineupLink.VirtualOutputHost.dll", "lineup-link");
            }
            return ("Lineup.Plugin.SiliconDust.HDHomeRun.VirtualOutputHost.dll", "hdhomerun");
        }

        private async Task WaitForReadyAsync()
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (_worker!.HasExited)
                {
                    throw new InvalidOperationException($"Virtual output worker exited: {await _output!} {await _error!}");
                }
                try
                {
                    var path = _lineupLinkToken is null ? "/lineup_status.json" : $"{LineupLinkProtocol.DevicePath(DeviceId.Value)}/manifest";
                    if (_m3u)
                    {
                        path = "/" + M3uOutputPlaylistBuilder.PlaylistPath;
                    }
                    using var response = await Client.GetAsync(path, TestContext.Current.CancellationToken);
                    _lastReadiness = $"HTTP {(int)response.StatusCode} after {elapsed.Elapsed}.";
                    if (_lineupLinkToken is not null && response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        return;
                    }
                    response.EnsureSuccessStatusCode();
                    return;
                }
                catch (HttpRequestException exception)
                {
                    _lastReadiness = $"{exception.GetType().Name} after {elapsed.Elapsed}: {exception.Message}";
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                }
            }
            throw new TimeoutException("Virtual output worker did not open its listener.");
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            try
            {
                if (_worker is not null)
                {
                    await TestProcessSupport.StopAndDrainAsync(_worker, _output ?? Task.CompletedTask, _error ?? Task.CompletedTask);
                }
            }
            finally
            {
                await _server.StopAsync(CancellationToken.None);
                _server.Dispose();
                _authority.Dispose();
            }
        }
    }
}
