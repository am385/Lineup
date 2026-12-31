using Lineup.Core.Settings;
using Lineup.Core.Storage;

namespace Lineup.Core.Streaming;

/// <summary>
/// Resolves channel numbers through the provider-neutral configured topology.
/// </summary>
public interface IStreamingRouteResolver
{
    /// <summary>Resolves a channel for one configured virtual device.</summary>
    Task<ResolvedStreamingRoute?> ResolveVirtualAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken = default);

    /// <summary>Gets the published lineup for one configured virtual device.</summary>
    Task<IReadOnlyList<ResolvedVirtualChannel>> GetVirtualLineupAsync(VirtualDeviceId virtualDeviceId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Canonical topology route from one virtual channel to its preferred physical source.
/// </summary>
public sealed record ResolvedStreamingRoute
{
    /// <summary>Gets the selected virtual device.</summary>
    public required VirtualDeviceDefinition VirtualDevice { get; init; }

    /// <summary>Gets the selected physical device.</summary>
    public required IPhysicalTunerDevice PhysicalDevice { get; init; }

    /// <summary>Gets the selected physical source channel.</summary>
    public required SourceChannelId SourceChannelId { get; init; }

    /// <summary>Gets ordered equivalent source candidates used for future failover.</summary>
    public required IReadOnlyList<SourceChannelId> SourceCandidates { get; init; }

    /// <summary>Gets a diagnostic URI for the selected physical source.</summary>
    public required Uri DiagnosticUri { get; init; }

    /// <summary>Gets the Core acquisition descriptor.</summary>
    public required StreamAcquisitionDescriptor Acquisition { get; init; }

    /// <summary>Gets ordered runtime candidates used for physical failover.</summary>
    public required IReadOnlyList<ResolvedStreamingCandidate> Candidates { get; init; }

    /// <summary>Gets the effective physical-stage profile for the preferred source.</summary>
    public required PhysicalTranscodeProfile PhysicalProfile { get; init; }

    /// <summary>Gets the effective virtual-stage profile for this output.</summary>
    public required VirtualTranscodeProfile VirtualProfile { get; init; }

    /// <summary>Gets how failover chooses among candidates when the preferred source's tuners are occupied.</summary>
    public CapacityPressurePolicy CapacityPressurePolicy { get; init; }

    /// <summary>Creates the preferred physical acquisition for compatibility callers.</summary>
    public ValueTask<IStreamSourceLease> OpenAsync(CancellationToken cancellationToken) => Candidates[0].OpenAsync(cancellationToken);
}

/// <summary>One ordered physical source candidate for a resolved virtual channel.</summary>
public sealed record ResolvedStreamingCandidate
{
    /// <summary>Gets the physical adapter.</summary>
    public required IPhysicalTunerDevice PhysicalDevice { get; init; }

    /// <summary>Gets the provider channel on the physical adapter.</summary>
    public required SourceChannelId SourceChannelId { get; init; }

    /// <summary>Gets the exact graph acquisition identity and capacity.</summary>
    public required StreamAcquisitionDescriptor Acquisition { get; init; }

    /// <summary>Gets the physical normalization profile belonging to this adapter.</summary>
    public required PhysicalTranscodeProfile PhysicalProfile { get; init; }

    /// <summary>Gets the physical source URI used for diagnostics.</summary>
    public required Uri DiagnosticUri { get; init; }

    /// <summary>Gets normalized provider metadata for the selected physical source channel.</summary>
    public IReadOnlyDictionary<string, string> SourceMetadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets an authoritative composition lookup failure, surfaced when this candidate is tried rather than disabling healthy failover candidates.</summary>
    internal PhysicalStreamAcquisitionException? ResolutionFailure { get; init; }

    /// <summary>Opens this exact physical source; Core owns its capacity lease.</summary>
    public async ValueTask<IStreamSourceLease> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ResolutionFailure is { } failure)
        {
            throw failure;
        }
        var lease = await PhysicalDevice.OpenStreamAsync(new PhysicalStreamRequest { ChannelId = SourceChannelId }, cancellationToken);
        return new PhysicalSourceLease(lease);
    }

    private sealed class PhysicalSourceLease(IPhysicalStreamLease lease) : IStreamSourceLease
    {
        /// <summary>Gets the stream.</summary>
        public Stream Stream => lease.Stream;

        /// <summary>Gets the content type.</summary>
        public string? ContentType => lease.ContentType;

        /// <inheritdoc />
        public IReadOnlyList<string> ResourceIds => lease.ResourceIds;

        /// <inheritdoc />
        public VideoEncodingSnapshot? VideoEncoding => lease.VideoEncoding;

        /// <inheritdoc />
        public StreamProcessingSnapshot? Processing => lease.Processing;

        /// <inheritdoc />
        public ValueTask DisposeAsync() => lease.DisposeAsync();
    }
}

/// <summary>
/// Lazily activates physical adapters, retries incomplete lineup initialization and superseded resolutions, and resolves current virtual routes.
/// </summary>
public sealed class StreamingRouteResolver : IStreamingRouteResolver
{
    private readonly ILineupSettingsService _settings;
    private readonly IPhysicalDeviceCatalog _catalog;
    private readonly IPhysicalLineupService _lineups;
    private readonly StreamingTopologyStore _topologyStore;
    private readonly IStreamingAdapterRegistry? _adapters;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private StreamingConfiguration? _activeConfiguration;

    /// <summary>Initializes the topology route resolver.</summary>
    public StreamingRouteResolver(ILineupSettingsService settings, IPhysicalDeviceCatalog catalog, IPhysicalLineupService lineups, StreamingTopologyStore topologyStore, IStreamingAdapterRegistry? adapters = null)
    {
        _settings = settings;
        _catalog = catalog;
        _lineups = lineups;
        _topologyStore = topologyStore;
        _adapters = adapters;
    }

    /// <summary>Resolves virtual asynchronously.</summary>
    /// <param name="virtualDeviceId">The virtual device ID value.</param>
    /// <param name="channelNumber">The channel number value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public Task<ResolvedStreamingRoute?> ResolveVirtualAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken = default) =>
        ResolveAsync(virtualDeviceId, channelNumber, cancellationToken);

    /// <summary>Gets virtual lineup asynchronously.</summary>
    /// <param name="virtualDeviceId">The virtual device ID value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async Task<IReadOnlyList<ResolvedVirtualChannel>> GetVirtualLineupAsync(VirtualDeviceId virtualDeviceId, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var configuration = _settings.Settings.Streaming;
            var virtualDevice = configuration.VirtualDevices.SingleOrDefault(device => device.Enabled && device.Id == virtualDeviceId)
                ?? throw new KeyNotFoundException("The requested configured virtual device was not found.");
            var physicalDefinitions = _adapters is null
                ? configuration.PhysicalDevices
                : VirtualDeviceSubscriptionResolver.Resolve(
                    virtualDevice,
                    configuration.PhysicalDevices,
                    _adapters.GetVirtual(virtualDevice.Adapter.Kind));
            var identities = await _topologyStore.ReadActiveAsync(cancellationToken);
            if (ReferenceEquals(configuration, _settings.Settings.Streaming))
            {
                return ChannelTopologyResolver.Resolve(virtualDevice, physicalDefinitions, identities).Channels;
            }
        }
    }

    private async Task<ResolvedStreamingRoute?> ResolveAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelNumber);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var route = await ResolveCurrentAsync(_settings.Settings.Streaming, virtualDeviceId, channelNumber, cancellationToken);
            if (route is not null)
            {
                return route;
            }
        }
    }

    private async Task<ResolvedStreamingRoute?> ResolveCurrentAsync(StreamingConfiguration configuration, VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken)
    {
        if (!configuration.PhysicalDevices.Any(device => device.Enabled))
        {
            throw new InvalidOperationException("No enabled physical streaming devices are configured.");
        }

        var virtualDevice = configuration.VirtualDevices.SingleOrDefault(device => device.Enabled && device.Id == virtualDeviceId)
            ?? throw new KeyNotFoundException("The requested configured virtual device was not found.");
        var physicalDefinitions = _adapters is null
            ? configuration.PhysicalDevices
            : VirtualDeviceSubscriptionResolver.Resolve(
                virtualDevice,
                configuration.PhysicalDevices,
                _adapters.GetVirtual(virtualDevice.Adapter.Kind));
        var identities = await _topologyStore.ReadActiveAsync(cancellationToken);
        if (!ReferenceEquals(configuration, _settings.Settings.Streaming))
        {
            return null;
        }
        var resolution = ChannelTopologyResolver.Resolve(virtualDevice, physicalDefinitions, identities);
        var channel = resolution.Channels.SingleOrDefault(candidate =>
            string.Equals(candidate.Number, channelNumber.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!_catalog.IsConfigurationCurrent(configuration) ||
            channel is null ||
            !channel.Sources.Any(source => _catalog.Devices.Any(device => device.Snapshot.Id == source.PhysicalDeviceId)))
        {
            await EnsureCatalogAsync(configuration, cancellationToken);
            if (!ReferenceEquals(configuration, _settings.Settings.Streaming))
            {
                return null;
            }
            identities = await _topologyStore.ReadActiveAsync(cancellationToken);
            if (!ReferenceEquals(configuration, _settings.Settings.Streaming))
            {
                return null;
            }
            resolution = ChannelTopologyResolver.Resolve(virtualDevice, physicalDefinitions, identities);
            channel = resolution.Channels.SingleOrDefault(candidate =>
                string.Equals(candidate.Number, channelNumber.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        if (channel is null)
        {
            throw new KeyNotFoundException($"Channel '{channelNumber}' is not available to virtual device {virtualDevice.Id}.");
        }
        var liveDevices = _catalog.Devices.ToDictionary(device => device.Snapshot.Id);
        var availableSources = channel.Sources.Where(source => liveDevices.ContainsKey(source.PhysicalDeviceId)).ToArray();
        if (availableSources.Length == 0)
        {
            throw new InvalidOperationException($"Channel '{channelNumber}' has no active physical source.");
        }
        var sourceId = availableSources[0];
        var physicalDevice = liveDevices[sourceId.PhysicalDeviceId];
        var physicalDefinition = configuration.PhysicalDevices.Single(device => device.Id == sourceId.PhysicalDeviceId);
        var diagnosticUri = CreateDiagnosticUri(physicalDevice, sourceId.ProviderKey);
        var definitions = configuration.PhysicalDevices.ToDictionary(device => device.Id);
        var sourceMetadata = identities.ToDictionary(identity => identity.Source.Id, identity => identity.Source.Metadata);
        var candidates = new List<ResolvedStreamingCandidate>();
        foreach (var candidate in availableSources)
        {
            var device = liveDevices[candidate.PhysicalDeviceId];
            var definition = definitions[candidate.PhysicalDeviceId];
            var candidateRequest = new PhysicalStreamRequest { ChannelId = candidate };
            var profile = definition.TranscodeOverrides.Apply(configuration.PhysicalDefaults);
            PhysicalStreamComposition? composition = null;
            PhysicalStreamAcquisitionException? resolutionFailure = null;
            try
            {
                if (device is IPhysicalStreamCompositionCapability capability)
                {
                    composition = await capability.ResolveCompositionAsync(candidateRequest, cancellationToken);
                }
            }
            catch (PhysicalStreamAcquisitionException exception)
            {
                resolutionFailure = exception;
            }
            var key = PhysicalAcquisitionKey.Create(candidateRequest);
            if (composition is not null)
            {
                key = key with { TuneKey = $"composition={composition.Revision}&encoding={System.Text.Json.JsonSerializer.Serialize(profile.HardwareEncoding)}" };
            }
            candidates.Add(new ResolvedStreamingCandidate
            {
                PhysicalDevice = device,
                SourceChannelId = candidate,
                DiagnosticUri = CreateDiagnosticUri(device, candidate.ProviderKey),
                SourceMetadata = sourceMetadata[candidate],
                ResolutionFailure = resolutionFailure,
                Acquisition = new StreamAcquisitionDescriptor(
                    candidate.PhysicalDeviceId,
                    key,
                    device.Snapshot.Capacity,
                    EnforceCapacity: resolutionFailure is null)
                {
                    Runtime = device,
                    AdapterKind = device.Snapshot.Kind,
                    Composition = composition,
                    CompositionEncoding = profile.HardwareEncoding
                },
                PhysicalProfile = profile
            });
        }
        if (!ReferenceEquals(configuration, _settings.Settings.Streaming))
        {
            return null;
        }
        return new ResolvedStreamingRoute
        {
            VirtualDevice = virtualDevice,
            PhysicalDevice = physicalDevice,
            SourceChannelId = sourceId,
            SourceCandidates = availableSources,
            DiagnosticUri = diagnosticUri,
            Candidates = candidates,
            Acquisition = candidates[0].Acquisition,
            PhysicalProfile = physicalDefinition.TranscodeOverrides.Apply(configuration.PhysicalDefaults),
            VirtualProfile = virtualDevice.TranscodeOverrides.Apply(configuration.VirtualDefaults),
            CapacityPressurePolicy = configuration.CapacityPressurePolicy
        };
    }

    private async Task EnsureCatalogAsync(StreamingConfiguration configuration, CancellationToken cancellationToken)
    {
        if (ReferenceEquals(Volatile.Read(ref _activeConfiguration), configuration) && _catalog.IsConfigurationCurrent(configuration))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!ReferenceEquals(configuration, _settings.Settings.Streaming))
            {
                return;
            }
            if (ReferenceEquals(_activeConfiguration, configuration) && _catalog.IsConfigurationCurrent(configuration))
            {
                return;
            }
            Volatile.Write(ref _activeConfiguration, null);
            var results = await _lineups.RefreshAsync(configuration, cancellationToken);
            if (results.All(result => result.Succeeded))
            {
                Volatile.Write(ref _activeConfiguration, configuration);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Uri CreateDiagnosticUri(IPhysicalTunerDevice device, string providerKey)
    {
        return device is IPhysicalStreamDiagnosticCapability capability
            ? capability.CreateDiagnosticUri(providerKey)
            : new Uri($"lineup://physical/{device.Snapshot.Id.Value:D}/{Uri.EscapeDataString(providerKey)}");
    }
}
