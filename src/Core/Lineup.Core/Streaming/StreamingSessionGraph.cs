using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Lineup.Core.Streaming;

/// <summary>
/// Describes one reusable transform stage in an ordered streaming pipeline.
/// </summary>
/// <param name="Key">Canonical identity for the bytes produced by this stage.</param>
/// <param name="Transform">Transform factory input used only when the canonical node does not already exist.</param>
public sealed record StreamTransformStage(StreamTransformKey Key, IStreamTransform Transform)
{
    /// <summary>Gets optional preflight input for the first stage of a new pipeline, never for a shared stage.</summary>
    public StreamStartupInput? StartupInput { get; init; }

    /// <summary>Gets an optional validated startup attempt before using the standard transform at the live edge.</summary>
    public IStreamStartupTransform? StartupTransform { get; init; }

    /// <summary>Gets an optional alignment check required to claim reserved input and run the startup transform, if configured.</summary>
    public StreamStartupAlignment? StartupAlignment { get; init; }
}

/// <summary>Locates a safe start within a bounded snapshot of contiguous, reserved input.</summary>
/// <param name="MaximumBytes">The maximum number of queued bytes to inspect.</param>
/// <param name="FindOffset">Returns an offset within the snapshot, or null if replay is unsafe.</param>
public sealed record StreamStartupAlignment(int MaximumBytes, Func<ReadOnlyMemory<byte>, int?> FindOffset);

/// <summary>
/// Describes one capacity-controlled physical acquisition.
/// </summary>
/// <param name="DeviceId">Physical device that owns the source.</param>
/// <param name="AcquisitionKey">Canonical source and tune identity.</param>
/// <param name="Capacity">Current physical device capacity.</param>
/// <param name="EnforceCapacity">Whether the graph acquires capacity itself; false when the factory selects among failover candidates.</param>
public sealed record StreamAcquisitionDescriptor(PhysicalDeviceId DeviceId, PhysicalAcquisitionKey AcquisitionKey, PhysicalTunerCapacity Capacity, bool EnforceCapacity = true)
{
    private static readonly ConditionalWeakTable<IPhysicalTunerDevice, RuntimeIdentity> _runtimeIdentities = new();

    /// <summary>Gets the host runtime captured when this route was resolved, without changing the plugin contract.</summary>
    internal IPhysicalTunerDevice? Runtime { get; init; }

    /// <summary>Gets the authorized multi-source definition captured during route resolution.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal PhysicalStreamComposition? Composition { get; init; }

    /// <summary>Gets the configured physical encoder selection for a generated composition.</summary>
    internal HardwareEncodingSettings CompositionEncoding { get; init; } = new();

    /// <summary>Gets the adapter kind captured when the physical route was resolved.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AdapterKind { get; init; }

    /// <summary>Gets the exact source identity, including tune parameters and the captured adapter generation.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceIdentity => System.Text.Json.JsonSerializer.Serialize(new { DeviceId, AcquisitionKey, RuntimeId = GetRuntimeId(Runtime) });

    /// <summary>Gets the process-local identity of one adapter instance.</summary>
    internal static Guid GetRuntimeId(IPhysicalTunerDevice? runtime) =>
        runtime is null ? Guid.Empty : _runtimeIdentities.GetValue(runtime, _ => new RuntimeIdentity(Guid.NewGuid())).Id;

    private sealed record RuntimeIdentity(Guid Id);
}

/// <summary>
/// Owns a readable source used by the streaming session graph.
/// </summary>
public interface IStreamSourceLease : IAsyncDisposable
{
    /// <summary>Gets the readable source.</summary>
    Stream Stream { get; }

    /// <summary>Gets the source content type when known.</summary>
    string? ContentType { get; }

    /// <summary>Gets producer-reported video encoding, or null when the source does not report an encoder.</summary>
    VideoEncodingSnapshot? VideoEncoding => null;

    /// <summary>Gets producer-reported codec and transport operations.</summary>
    StreamProcessingSnapshot? Processing => null;

    /// <summary>Gets process resource identities reported by this producer.</summary>
    IReadOnlyList<string> ResourceIds => [];
}

/// <summary>
/// Creates one physical source acquisition.
/// </summary>
/// <param name="cancellationToken">Stops source creation.</param>
/// <returns>An owned readable source.</returns>
public delegate ValueTask<IStreamSourceLease> StreamAcquisitionFactory(CancellationToken cancellationToken);

/// <summary>
/// Creates one reusable transform over a shared input subscription.
/// </summary>
public interface IStreamTransform
{
    /// <summary>Starts the transform and returns its owned output.</summary>
    ValueTask<IStreamSourceLease> StartAsync(Stream input, CancellationToken cancellationToken);
}

/// <summary>Attempts to start a transform without publishing an incomplete output.</summary>
public interface IStreamStartupTransform
{
    /// <summary>Returns verified output, or null after releasing an unsuccessful attempt so the graph can retry with fresh input.</summary>
    /// <param name="input">The active input subscription.</param>
    /// <param name="cancellationToken">Stops startup and its owned processing.</param>
    ValueTask<IStreamSourceLease?> TryStartAsync(Stream input, CancellationToken cancellationToken);
}

/// <summary>
/// Owns one consumer subscription to the session graph.
/// </summary>
public interface IStreamSessionLease : IAsyncDisposable
{
    /// <summary>Gets the unique consumer session identity.</summary>
    StreamSessionId SessionId { get; }

    /// <summary>Gets the stable identity of the shared graph node serving this subscription.</summary>
    string ProducerNodeId { get; }

    /// <summary>Gets the readable shared output.</summary>
    Stream Stream { get; }

    /// <summary>Gets the output content type when known.</summary>
    string? ContentType { get; }
}

/// <summary>Owns an unread acquisition subscription until one processor claims it or startup ends.</summary>
/// <param name="lease">The graph subscription reserved for startup.</param>
/// <param name="maximumAge">The exclusive maximum age of the oldest queued bytes at handoff.</param>
public sealed class StreamStartupInput(IStreamSessionLease lease, TimeSpan maximumAge) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private IStreamSessionLease? _lease = lease;

    /// <summary>Takes recent input once; otherwise leaves it for disposal.</summary>
    public IStreamSessionLease? TryTake(int minimumBytes = 0) => TryTake(null, minimumBytes);

    /// <summary>Takes recent input only from the exact parent node when one is specified.</summary>
    internal IStreamSessionLease? TryTake(object? parent, int minimumBytes = 0, StreamStartupAlignment? alignment = null)
    {
        lock (_gate)
        {
            if (_lease is not { } lease || !StreamingSessionGraph.CanStartFromBuffer(lease, parent, maximumAge, minimumBytes) ||
                alignment is not null && !StreamingSessionGraph.TryAlignStartupInput(lease, alignment, maximumAge))
            {
                return null;
            }
            _lease = null;
            return lease;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        IStreamSessionLease? input;
        lock (_gate)
        {
            input = _lease;
            _lease = null;
        }
        return input?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}

/// <summary>
/// Describes one active shared stream node.
/// </summary>
/// <param name="Kind">Acquisition, composition or transform.</param>
/// <param name="Key">Stable diagnostic key.</param>
/// <param name="ReceiverCount">Current direct receiver count.</param>
/// <param name="IsRunning">Whether the node producer is active.</param>
/// <param name="IsWarm">Whether the node has no consumers and is waiting for its reuse period to expire.</param>
/// <param name="TotalSubscriptions">Total subscriptions accepted by this node generation.</param>
public sealed record StreamNodeDiagnostics(string Kind, string Key, int ReceiverCount, bool IsRunning, bool IsWarm = false, long TotalSubscriptions = 0)
{
    /// <summary>Gets the stable identity of this runtime node.</summary>
    public string NodeId { get; init; } = "";

    /// <summary>Gets the stable identity of the parent node, or <see langword="null"/> for a physical acquisition.</summary>
    public string? ParentNodeId { get; init; }

    /// <summary>Gets all declared source parents for a composition; empty for ordinary single-parent nodes.</summary>
    public IReadOnlyList<string> ParentNodeIds { get; init; } = [];

    /// <summary>Gets the owning physical device for an acquisition node.</summary>
    public PhysicalDeviceId? PhysicalDeviceId { get; init; }

    /// <summary>Gets the acquired physical source channel for an acquisition node.</summary>
    public SourceChannelId? SourceChannelId { get; init; }

    /// <summary>Gets the transform stage name for a transform node.</summary>
    public string? Stage { get; init; }

    /// <summary>Gets the encoder outcome reported by this running node.</summary>
    public VideoEncodingSnapshot? VideoEncoding { get; init; }

    /// <summary>Gets the effective codec and transport operations of this node.</summary>
    public StreamProcessingSnapshot? Processing { get; init; }

    /// <summary>Gets process resource identities belonging to this running producer.</summary>
    public IReadOnlyList<string> ResourceIds { get; init; } = [];

    /// <summary>Gets producer measurements taken once before subscriber fan-out.</summary>
    public StreamBitRateSnapshot? BitRates { get; init; }
}

/// <summary>
/// Immutable diagnostic snapshot of the provider-neutral stream graph.
/// </summary>
/// <param name="Nodes">Active acquisition and transform nodes.</param>
/// <param name="Capacity">Physical capacity state.</param>
public sealed record StreamingSessionGraphDiagnostics(IReadOnlyList<StreamNodeDiagnostics> Nodes, IReadOnlyList<PhysicalCapacityDiagnostics> Capacity)
{
    /// <summary>Gets distinct queued payload bytes retained across the graph.</summary>
    public long BufferedBytes { get; init; }

    /// <summary>Gets the number of subscriptions evicted for buffering limits.</summary>
    public long BufferEvictions { get; init; }

    /// <summary>Gets the last 64 unexpected producer completions; reconnect creates a new route acquisition.</summary>
    public IReadOnlyList<StreamTermination> RecentTerminations { get; init; } = [];
}

/// <summary>Describes a safe terminal reason without exposing source addresses or raw exceptions.</summary>
/// <param name="NodeId">Producer identity used by stream diagnostics.</param>
/// <param name="Kind">Acquisition or transform.</param>
/// <param name="Reason">Stable terminal reason.</param>
/// <param name="ObservedAtUtc">Termination time.</param>
/// <param name="CorrelationId">Originating trace identity.</param>
public sealed record StreamTermination(string NodeId, string Kind, string Reason, DateTimeOffset ObservedAtUtc, string? CorrelationId);

/// <summary>
/// Shares physical acquisitions and identical transforms across consumer sessions.
/// </summary>
public interface IStreamingSessionGraph
{
    /// <summary>Acquires a subscription to a shared physical source.</summary>
    ValueTask<IStreamSessionLease> AcquireAsync(StreamAcquisitionDescriptor descriptor, StreamAcquisitionFactory acquisitionFactory, CancellationToken cancellationToken = default);

    /// <summary>Acquires a subscription to a shared transform over a physical source.</summary>
    ValueTask<IStreamSessionLease> AcquireTransformAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamTransformKey transformKey,
        StreamAcquisitionFactory acquisitionFactory,
        IStreamTransform transform,
        CancellationToken cancellationToken = default
    );

    /// <summary>Acquires an ordered reusable transform pipeline, optionally granting its processing-input subscriber bounded startup grace.</summary>
    ValueTask<IStreamSessionLease> AcquirePipelineAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        IReadOnlyList<StreamTransformStage> stages,
        TimeSpan keepWarmPeriod,
        CancellationToken cancellationToken = default,
        bool processingInput = false
    );

    /// <summary>Gets or creates metadata scoped to the lifetime of one shared physical acquisition.</summary>
    Task<T> GetOrCreateAcquisitionMetadataAsync<T>(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string metadataKey,
        Func<Stream, CancellationToken, Task<T>> metadataFactory,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets complete metadata or performs one shared delayed refresh when the cached result remains provisional.</summary>
    Task<T> GetOrRefreshAcquisitionMetadataAsync<T>(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string metadataKey,
        Func<Stream, CancellationToken, Task<T>> metadataFactory,
        AcquisitionMetadataRefreshPolicy<T> refreshPolicy,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets immutable active graph and capacity diagnostics.</summary>
    StreamingSessionGraphDiagnostics GetDiagnostics();

    /// <summary>Reports, without reserving or reclaiming, whether the acquisition can start now by reusing a stream or using free physical capacity.</summary>
    bool CanAcquireWithoutReclaim(StreamAcquisitionDescriptor descriptor);

    /// <summary>Rejects new sessions and stops transforms before acquisitions; cancellation bounds waiting without skipping acquisition stop signals.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>Defines completeness, merge, and retry behavior for successful but provisional acquisition metadata.</summary>
public sealed record AcquisitionMetadataRefreshPolicy<T>
{
    /// <summary>Gets the predicate that determines whether metadata is complete enough to reuse.</summary>
    public required Func<T, bool> IsReusable { get; init; }

    /// <summary>Gets the function that retains the richest fields from the prior and refreshed observations.</summary>
    public required Func<T, T, T> Merge { get; init; }

    /// <summary>Gets the delay before refreshing one provisional observation.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the maximum duration of each shared metadata operation, including source acquisition.</summary>
    public TimeSpan OperationTimeout { get; init; } = Timeout.InfiniteTimeSpan;

    /// <summary>Gets how long a caller waits for a shared refresh before using the provisional observation.</summary>
    public TimeSpan RefreshWaitTimeout { get; init; } = Timeout.InfiniteTimeSpan;
}

/// <summary>
/// Thread-safe, reference-counted provider-neutral streaming session graph.
/// </summary>
public sealed class StreamingSessionGraph : IStreamingSessionGraph
{
    private const int BufferSize = 64 * 1024;
    // Allow discovery and initial draining without relaxing steady-state or memory limits.
    private static readonly TimeSpan _processingStartupGrace = TimeSpan.FromSeconds(35);
    private readonly StreamBufferBudget _buffers;
    private readonly IPhysicalCapacityLeaseRegistry _capacity;
    private readonly ILogger<StreamingSessionGraph> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly PhysicalDeviceRuntimeState? _runtimes;
    private readonly IMediaWorkAdmission _mediaWork;
    private readonly Func<TimeSpan> _sourceKeepWarmPeriod;
    private readonly ConcurrentDictionary<AcquisitionNodeKey, SharedNode> _acquisitions = [];
    private readonly ConcurrentDictionary<TransformNodeKey, SharedNode> _transforms = [];
    private readonly ConcurrentDictionary<AcquisitionMetadataKey, Lazy<Task<AcquisitionMetadataSnapshot>>> _metadata = [];
    private readonly Lock _lifecycleGate = new();
    private readonly ConcurrentQueue<StreamTermination> _terminations = new();
    private bool _isStopping;

    /// <summary>Initializes the shared graph.</summary>
    public StreamingSessionGraph(IPhysicalCapacityLeaseRegistry capacity, ILogger<StreamingSessionGraph> logger)
        : this(capacity, logger, TimeProvider.System)
    {
    }

    /// <summary>Initializes the shared graph with a clock for metadata timing and keep-warm expiration.</summary>
    internal StreamingSessionGraph(IPhysicalCapacityLeaseRegistry capacity, ILogger<StreamingSessionGraph> logger, TimeProvider timeProvider)
        : this(capacity, logger, timeProvider, null)
    {
    }

    /// <summary>Initializes the graph with catalog admission and retirement notifications.</summary>
    internal StreamingSessionGraph(
        IPhysicalCapacityLeaseRegistry capacity,
        ILogger<StreamingSessionGraph> logger,
        TimeProvider timeProvider,
        PhysicalDeviceRuntimeState? runtimes,
        StreamingResourceOptions? resources = null,
        IMediaWorkAdmission? mediaWork = null,
        Func<TimeSpan>? sourceKeepWarmPeriod = null,
        ArrayPool<byte>? payloadPool = null
    )
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _capacity = capacity;
        _logger = logger;
        _timeProvider = timeProvider;
        _runtimes = runtimes;
        _buffers = new(resources ?? new(), timeProvider, payloadPool);
        _mediaWork = mediaWork ?? new MediaWorkAdmission(resources ?? new());
        _sourceKeepWarmPeriod = sourceKeepWarmPeriod ?? (() => TimeSpan.Zero);
        if (_runtimes is not null)
        {
            _runtimes.Retiring += RetireDevicesAsync;
        }
    }

    /// <summary>Executes acquire asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public ValueTask<IStreamSessionLease> AcquireAsync(StreamAcquisitionDescriptor descriptor, StreamAcquisitionFactory acquisitionFactory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(acquisitionFactory);
        ValidateDescriptor(descriptor);
        return AcquirePipelineAsync(descriptor, acquisitionFactory, [], TimeSpan.Zero, cancellationToken);
    }

    /// <summary>Executes acquire transform asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="transformKey">The transform key value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="transform">The transform value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public ValueTask<IStreamSessionLease> AcquireTransformAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamTransformKey transformKey,
        StreamAcquisitionFactory acquisitionFactory,
        IStreamTransform transform,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(acquisitionFactory);
        ArgumentNullException.ThrowIfNull(transform);
        ValidateDescriptor(descriptor);
        if (string.IsNullOrWhiteSpace(transformKey.Stage) || string.IsNullOrWhiteSpace(transformKey.SettingsKey))
        {
            throw new ArgumentException("Transform stage and settings keys are required.", nameof(transformKey));
        }

        return AcquirePipelineAsync(
            descriptor,
            acquisitionFactory,
            [new StreamTransformStage(transformKey, transform)],
            TimeSpan.Zero,
            cancellationToken);
    }

    /// <summary>Executes acquire pipeline asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="stages">The stages value.</param>
    /// <param name="keepWarmPeriod">The keep warm period value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <param name="processingInput">Whether the subscriber feeds a processor needing one-time discovery and startup buffering.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<IStreamSessionLease> AcquirePipelineAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        IReadOnlyList<StreamTransformStage> stages,
        TimeSpan keepWarmPeriod,
        CancellationToken cancellationToken = default,
        bool processingInput = false
    )
    {
        ArgumentNullException.ThrowIfNull(acquisitionFactory);
        ArgumentNullException.ThrowIfNull(stages);
        ValidateDescriptor(descriptor);
        if (keepWarmPeriod < TimeSpan.Zero || keepWarmPeriod > TimeSpan.FromMinutes(5))
        {
            throw new ArgumentOutOfRangeException(nameof(keepWarmPeriod), keepWarmPeriod, "Keep-warm period must be between zero and five minutes.");
        }
        foreach (var stage in stages)
        {
            ArgumentNullException.ThrowIfNull(stage);
            ArgumentNullException.ThrowIfNull(stage.Transform);
            if (string.IsNullOrWhiteSpace(stage.Key.Stage) || string.IsNullOrWhiteSpace(stage.Key.SettingsKey))
            {
                throw new ArgumentException("Transform stage and settings keys are required.", nameof(stages));
            }
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SharedNode node;
            IStreamSessionLease? createdLease = null;
            Task? cleanup = null;
            lock (_lifecycleGate)
            {
                ThrowIfStopping();
                ThrowIfRuntimeUnavailable(descriptor);
                GraphNodeKey key = AcquisitionNodeKey.Create(descriptor);
                node = GetOrCreateAcquisitionNode(descriptor, acquisitionFactory);
                foreach (var stage in stages)
                {
                    if (!node.CanSubscribe)
                    {
                        cleanup = node.Completion;
                        break;
                    }
                    var transformKey = new TransformNodeKey(key, stage.Key);
                    node = GetOrCreateTransformNode(node, transformKey, stage, key is AcquisitionNodeKey ? stage.StartupInput : null);
                    key = transformKey;
                }
                if (cleanup is null && !node.TrySubscribe(keepWarmPeriod, out createdLease, processingInput ? _processingStartupGrace : TimeSpan.Zero))
                {
                    cleanup = node.Completion;
                }
            }
            if (cleanup is not null)
            {
                await cleanup.WaitAsync(cancellationToken);
                continue;
            }
            if (createdLease is null)
            {
                throw new InvalidOperationException("The shared stream did not create a subscription.");
            }
            try
            {
                await node.Started.WaitAsync(cancellationToken);
                ThrowIfRuntimeUnavailable(descriptor);
                return createdLease;
            }
            catch (SharedParentStoppedException)
            {
                await createdLease.DisposeAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                await createdLease.DisposeAsync();
                throw;
            }
        }
    }

    /// <summary>Gets or create acquisition metadata asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="metadataKey">The metadata key value.</param>
    /// <param name="metadataFactory">The metadata factory value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <typeparam name="T">Type represented by the generic parameter.</typeparam>
    /// <returns>The operation's result.</returns>
    public async Task<T> GetOrCreateAcquisitionMetadataAsync<T>(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string metadataKey,
        Func<Stream, CancellationToken, Task<T>> metadataFactory,
        CancellationToken cancellationToken = default
    )
        => await GetAcquisitionMetadataAsync(
            descriptor,
            acquisitionFactory,
            metadataKey,
            metadataFactory,
            refreshPolicy: null,
            cancellationToken);

    /// <summary>Gets or refresh acquisition metadata asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="metadataKey">The metadata key value.</param>
    /// <param name="metadataFactory">The metadata factory value.</param>
    /// <param name="refreshPolicy">The refresh policy value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <typeparam name="T">Type represented by the generic parameter.</typeparam>
    /// <returns>The operation's result.</returns>
    public async Task<T> GetOrRefreshAcquisitionMetadataAsync<T>(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string metadataKey,
        Func<Stream, CancellationToken, Task<T>> metadataFactory,
        AcquisitionMetadataRefreshPolicy<T> refreshPolicy,
        CancellationToken cancellationToken = default
    )
        => await GetAcquisitionMetadataAsync(
            descriptor,
            acquisitionFactory,
            metadataKey,
            metadataFactory,
            refreshPolicy,
            cancellationToken);

    private async Task<T> GetAcquisitionMetadataAsync<T>(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string metadataKey,
        Func<Stream, CancellationToken, Task<T>> metadataFactory,
        AcquisitionMetadataRefreshPolicy<T>? refreshPolicy,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(acquisitionFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataKey);
        ArgumentNullException.ThrowIfNull(metadataFactory);
        if (refreshPolicy is not null)
        {
            ArgumentNullException.ThrowIfNull(refreshPolicy.IsReusable);
            ArgumentNullException.ThrowIfNull(refreshPolicy.Merge);
            if (refreshPolicy.RetryDelay < TimeSpan.Zero || refreshPolicy.RetryDelay > TimeSpan.FromSeconds(30))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(refreshPolicy),
                    refreshPolicy.RetryDelay,
                    "The metadata refresh delay must be between zero and 30 seconds.");
            }
            ValidateMetadataTimeout(refreshPolicy.OperationTimeout, nameof(refreshPolicy.OperationTimeout));
            ValidateMetadataTimeout(refreshPolicy.RefreshWaitTimeout, nameof(refreshPolicy.RefreshWaitTimeout));
        }
        ValidateDescriptor(descriptor);

        SharedNode node;
        AcquisitionNodeKey acquisitionKey;
        AcquisitionMetadataKey key;
        Lazy<Task<AcquisitionMetadataSnapshot>> lazy;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lifecycleGate)
            {
                ThrowIfStopping();
                ThrowIfRuntimeUnavailable(descriptor);
                acquisitionKey = AcquisitionNodeKey.Create(descriptor);
                node = GetOrCreateAcquisitionNode(descriptor, acquisitionFactory);
                if (node.CanSubscribe)
                {
                    key = new AcquisitionMetadataKey(acquisitionKey, metadataKey, node);
                    lazy = _metadata.GetOrAdd(key, _ => CreateMetadataFactory(node, metadataFactory, refreshPolicy?.OperationTimeout ?? Timeout.InfiniteTimeSpan));
                    _ = lazy.Value;
                    break;
                }
            }
            await node.Completion.WaitAsync(cancellationToken);
        }

        var snapshot = await AwaitMetadataAsync<T>(key, lazy, cancellationToken);
        ThrowIfRuntimeUnavailable(descriptor);
        if (refreshPolicy is null || refreshPolicy.IsReusable(snapshot.Value))
        {
            return snapshot.Value;
        }
        if (snapshot.RefreshAttempted)
        {
            _metadata.TryRemove(new KeyValuePair<AcquisitionMetadataKey, Lazy<Task<AcquisitionMetadataSnapshot>>>(key, lazy));
            return snapshot.Value;
        }

        var remainingDelay = refreshPolicy.RetryDelay - (_timeProvider.GetUtcNow() - snapshot.ObservedAtUtc);
        if (remainingDelay > TimeSpan.Zero)
        {
            await Task.Delay(remainingDelay, _timeProvider, cancellationToken);
        }
        ThrowIfRuntimeUnavailable(descriptor);

        var replacement = CreateMetadataFactory(
            node,
            async (stream, token) => refreshPolicy.Merge(snapshot.Value, await metadataFactory(stream, token)),
            refreshPolicy.OperationTimeout,
            refreshAttempted: true);
        if (!_metadata.TryUpdate(key, replacement, lazy))
        {
            if (!_metadata.TryGetValue(key, out replacement))
            {
                return snapshot.Value;
            }
        }

        AcquisitionMetadataValue<T> refreshed;
        try
        {
            refreshed = await AwaitMetadataAsync<T>(
                key,
                replacement,
                cancellationToken,
                refreshPolicy.RefreshWaitTimeout,
                evictOnTimeout: false);
        }
        catch (TimeoutException)
        {
            return snapshot.Value;
        }
        if (!refreshPolicy.IsReusable(refreshed.Value))
        {
            _metadata.TryRemove(new KeyValuePair<AcquisitionMetadataKey, Lazy<Task<AcquisitionMetadataSnapshot>>>(key, replacement));
        }
        return refreshed.Value;
    }

    private Lazy<Task<AcquisitionMetadataSnapshot>> CreateMetadataFactory<T>(SharedNode node, Func<Stream, CancellationToken, Task<T>> metadataFactory, TimeSpan operationTimeout, bool refreshAttempted = false) =>
        new(
            async () =>
            {
                using var timeout = operationTimeout == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(operationTimeout, _timeProvider);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(node.LifetimeToken, timeout?.Token ?? CancellationToken.None);
                var operationToken = operation.Token;
                try
                {
                    await using var lease = await SubscribeNodeAsync(node, operationToken, _processingStartupGrace);
                    var value = (object?)await metadataFactory(lease.Stream, operationToken)
                        ?? throw new InvalidOperationException("Shared acquisition metadata cannot be null.");
                    operationToken.ThrowIfCancellationRequested();
                    return new AcquisitionMetadataSnapshot(value, _timeProvider.GetUtcNow(), refreshAttempted);
                }
                catch (OperationCanceledException exception) when (timeout?.IsCancellationRequested == true)
                {
                    throw new TimeoutException($"Shared acquisition metadata did not complete within {operationTimeout}.", exception);
                }
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

    private async Task<AcquisitionMetadataValue<T>> AwaitMetadataAsync<T>(
        AcquisitionMetadataKey key,
        Lazy<Task<AcquisitionMetadataSnapshot>> lazy,
        CancellationToken cancellationToken,
        TimeSpan waitTimeout = default,
        bool evictOnTimeout = true
    )
    {
        try
        {
            var snapshot = waitTimeout == default || waitTimeout == Timeout.InfiniteTimeSpan
                ? await lazy.Value.WaitAsync(cancellationToken)
                : await lazy.Value.WaitAsync(waitTimeout, _timeProvider, cancellationToken);
            return new AcquisitionMetadataValue<T>((T)snapshot.Value, snapshot.ObservedAtUtc, snapshot.RefreshAttempted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException) when (!evictOnTimeout)
        {
            throw;
        }
        catch
        {
            _metadata.TryRemove(new KeyValuePair<AcquisitionMetadataKey, Lazy<Task<AcquisitionMetadataSnapshot>>>(key, lazy));
            throw;
        }
    }

    private static void ValidateMetadataTimeout(TimeSpan timeout, string parameterName)
    {
        if (timeout != Timeout.InfiniteTimeSpan && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5)))
        {
            throw new ArgumentOutOfRangeException(parameterName, timeout, "The metadata timeout must be infinite or between zero and five minutes.");
        }
    }

    /// <summary>Reports, without reserving or reclaiming, whether the acquisition can start now by reusing a stream or using free physical capacity.</summary>
    /// <param name="descriptor">The candidate acquisition.</param>
    /// <returns>Whether an existing node is reusable or the registry has room for every required source.</returns>
    public bool CanAcquireWithoutReclaim(StreamAcquisitionDescriptor descriptor)
    {
        ValidateDescriptor(descriptor);
        if (_acquisitions.TryGetValue(AcquisitionNodeKey.Create(descriptor), out var existing) && existing.CanSubscribe)
        {
            return true;
        }
        if (!descriptor.EnforceCapacity)
        {
            return false;
        }
        var runtimeId = StreamAcquisitionDescriptor.GetRuntimeId(descriptor.Runtime);
        PhysicalAcquisitionKey[] keys = descriptor.Composition is { } plan
            ? plan.Inputs.Where(input => input.Available)
                .Select(input => CompositionDependency(descriptor, input.Request).AcquisitionKey with { RuntimeId = runtimeId }).ToArray()
            : [descriptor.AcquisitionKey with { RuntimeId = runtimeId }];
        return _capacity.CanAcquire(descriptor.DeviceId, keys, descriptor.Capacity);
    }

    /// <summary>Gets diagnostics.</summary>
    /// <returns>The operation's result.</returns>
    public StreamingSessionGraphDiagnostics GetDiagnostics()
    {
        var nodes = _acquisitions.Values
            .Concat(_transforms.Values)
            .Select(node => node.GetDiagnostics())
            .OrderBy(node => node.Kind, StringComparer.Ordinal)
            .ThenBy(node => node.Key, StringComparer.Ordinal)
            .ToArray();
        return new StreamingSessionGraphDiagnostics(nodes, _capacity.GetDiagnostics())
        {
            BufferedBytes = _buffers.RetainedBytes,
            BufferEvictions = _buffers.Evictions,
            RecentTerminations = _terminations.ToArray()
        };
    }

    /// <summary>Stops the streaming session graph asynchronously.</summary>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task that completes when the operation has finished.</returns>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        SharedNode[] transforms;
        SharedNode[] acquisitions;
        lock (_lifecycleGate)
        {
            _isStopping = true;
            transforms = _transforms.Values.ToArray();
            acquisitions = _acquisitions.Values.ToArray();
        }

        try
        {
            foreach (var node in transforms)
            {
                node.Stop();
            }
            await Task.WhenAll(transforms.Select(node => node.Completion)).WaitAsync(cancellationToken);
        }
        finally
        {
            foreach (var node in acquisitions)
            {
                node.Stop();
            }
            _buffers.Dispose();
        }
        await Task.WhenAll(acquisitions.Select(node => node.Completion)).WaitAsync(cancellationToken);
    }

    private async Task RetireDevicesAsync(IReadOnlyList<IPhysicalTunerDevice> devices)
    {
        var deviceIds = devices.Select(device => device.Snapshot.Id).ToHashSet();
        SharedNode[] retired;
        lock (_lifecycleGate)
        {
            retired = _transforms.Where(pair => deviceIds.Contains(GetAcquisition(pair.Key).DeviceId)).Select(pair => pair.Value)
                .Concat(_acquisitions.Where(pair => deviceIds.Contains(pair.Key.DeviceId)).Select(pair => pair.Value)).ToArray();
            foreach (var node in retired)
            {
                node.Stop();
            }
        }
        await Task.WhenAll(retired.Select(node => node.Completion));
    }

    private static AcquisitionNodeKey GetAcquisition(GraphNodeKey key) =>
        key is TransformNodeKey transform ? GetAcquisition(transform.Parent) : (AcquisitionNodeKey)key;

    private void ThrowIfRuntimeUnavailable(StreamAcquisitionDescriptor descriptor)
    {
        if (descriptor.Runtime is { } runtime && _runtimes is not null && !_runtimes.IsCurrent(runtime))
        {
            throw new InvalidOperationException("The physical device runtime changed. Resolve a new route before opening or probing the stream.");
        }
    }

    private SharedNode GetOrCreateAcquisitionNode(StreamAcquisitionDescriptor descriptor, StreamAcquisitionFactory acquisitionFactory)
    {
        var eligible = descriptor.Composition is null && descriptor.Runtime is IPhysicalStreamRetentionCapability policy && policy.CanRetainSource(descriptor.AcquisitionKey.ChannelId);
        var retention = eligible ? _sourceKeepWarmPeriod() : TimeSpan.Zero;
        if (retention < TimeSpan.Zero || retention > TimeSpan.FromMinutes(5))
        {
            throw new InvalidOperationException("Source keep-warm period must be between zero and five minutes.");
        }
        var key = AcquisitionNodeKey.Create(descriptor);
        var node = _acquisitions.GetOrAdd(
            key,
            _ => new SharedNode(
                descriptor.Composition is null ? "acquisition" : "composition",
                key,
                async lifetime =>
                {
                    if (descriptor.Composition is not null)
                    {
                        return await OpenCompositionAsync(descriptor, lifetime);
                    }
                    if (!descriptor.EnforceCapacity)
                    {
                        return await acquisitionFactory(lifetime);
                    }
                    var capacityKey = descriptor.AcquisitionKey with { RuntimeId = StreamAcquisitionDescriptor.GetRuntimeId(descriptor.Runtime) };
                    var capacityLease = await _capacity.TryAcquireAsync(descriptor.DeviceId, capacityKey, descriptor.Capacity, lifetime)
                        ?? await ReclaimPhysicalCapacityAsync(descriptor.DeviceId, new HashSet<AcquisitionNodeKey> { key },
                            () => _capacity.TryAcquireAsync(descriptor.DeviceId, capacityKey, descriptor.Capacity, lifetime), lifetime)
                        ?? throw new StreamCapacityExceededException(descriptor.DeviceId, descriptor.Capacity);
                    try
                    {
                        var source = await acquisitionFactory(lifetime);
                        return new CompositeSourceLease(source, capacityLease);
                    }
                    catch
                    {
                        await capacityLease.DisposeAsync();
                        throw;
                    }
                },
                _logger,
                _timeProvider,
                completed =>
                {
                    RecordTermination(completed);
                    RemoveAcquisitionNode(key, completed);
                },
                _buffers,
                _mediaWork,
                descriptor.Composition?.Inputs.Select(input => AcquisitionNodeKey.Create(CompositionDependency(descriptor, input.Request)).NodeId).ToArray()));
        node.SetIdleRetention(retention);
        return node;
    }

    private static StreamAcquisitionDescriptor CompositionDependency(StreamAcquisitionDescriptor descriptor, PhysicalStreamRequest request) =>
        new(descriptor.DeviceId, PhysicalAcquisitionKey.Create(request), descriptor.Capacity)
        {
            Runtime = descriptor.Runtime,
            AdapterKind = descriptor.AdapterKind
        };

    private async ValueTask<IStreamSourceLease> OpenCompositionAsync(StreamAcquisitionDescriptor descriptor, CancellationToken cancellationToken)
    {
        var plan = descriptor.Composition ?? throw new InvalidOperationException("The composition plan is missing.");
        var runtime = descriptor.Runtime ?? throw new InvalidOperationException("A composition requires a captured physical runtime.");
        if (runtime is not IPhysicalStreamCompositionCapability compositor || plan.ChannelId != descriptor.AcquisitionKey.ChannelId ||
            plan.Inputs.Any(input => input.Request.ChannelId.PhysicalDeviceId != descriptor.DeviceId ||
                input.Request.ChannelId == descriptor.AcquisitionKey.ChannelId))
        {
            throw new InvalidOperationException("The composition contains invalid physical dependencies.");
        }
        var dependencies = plan.Inputs.ToDictionary(input => input.Request.ChannelId, input => CompositionDependency(descriptor, input.Request));
        var protectedKeys = dependencies.Values.Select(AcquisitionNodeKey.Create).ToHashSet();
        var reservations = new List<IAsyncDisposable>();
        lock (_lifecycleGate)
        {
            ThrowIfStopping();
            ThrowIfRuntimeUnavailable(descriptor);
            foreach (var key in protectedKeys)
            {
                if (_acquisitions.TryGetValue(key, out var node) && node.TryReserve() is { } reservation)
                {
                    reservations.Add(reservation);
                }
            }
        }
        var keys = plan.Inputs.Where(input => input.Available).Select(input => dependencies[input.Request.ChannelId].AcquisitionKey with
        {
            RuntimeId = StreamAcquisitionDescriptor.GetRuntimeId(runtime)
        }).ToArray();
        IReadOnlyList<IPhysicalCapacityLease>? capacityReservation = null;
        try
        {
            capacityReservation = await _capacity.TryAcquireGroupAsync(descriptor.DeviceId, keys, descriptor.Capacity, cancellationToken)
                ?? await ReclaimPhysicalCapacityAsync(descriptor.DeviceId, protectedKeys,
                    () => _capacity.TryAcquireGroupAsync(descriptor.DeviceId, keys, descriptor.Capacity, cancellationToken), cancellationToken)
                ?? throw new StreamCapacityExceededException(descriptor.DeviceId, descriptor.Capacity);
            async ValueTask<IPhysicalStreamLease> AcquireInputAsync(PhysicalStreamRequest request, CancellationToken token)
            {
                if (!dependencies.TryGetValue(request.ChannelId, out var dependency) ||
                    PhysicalAcquisitionKey.Create(request) != dependency.AcquisitionKey)
                {
                    throw new InvalidOperationException("The compositor requested an undeclared source dependency.");
                }
                try
                {
                    var lease = await AcquirePipelineAsync(dependency, async lifetime =>
                        new CompositionSourceLease(await runtime.OpenStreamAsync(request, lifetime)), [], TimeSpan.Zero, token, processingInput: true);
                    return new CompositionInputLease(lease);
                }
                catch (StreamCapacityExceededException)
                {
                    throw new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.Capacity, "source_capacity_exceeded",
                        "A composition input cannot reconnect because physical source capacity is exhausted.", true, descriptor.DeviceId, request.ChannelId);
                }
            }
            return new CompositionSourceLease(await compositor.OpenCompositionAsync(plan, AcquireInputAsync, descriptor.CompositionEncoding, cancellationToken));
        }
        finally
        {
            foreach (var lease in capacityReservation ?? [])
            {
                await lease.DisposeAsync();
            }
            foreach (var reservation in reservations)
            {
                await reservation.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Reclaims physical capacity on one device without interrupting active consumers: idle graph subtrees first, oldest idle first,
    /// then external idle owners one at a time, retrying allocation after each release and stopping once it succeeds.
    /// </summary>
    private async ValueTask<T?> ReclaimPhysicalCapacityAsync<T>(
        PhysicalDeviceId deviceId,
        IReadOnlySet<AcquisitionNodeKey> requested,
        Func<ValueTask<T?>> tryAcquire,
        CancellationToken cancellationToken
    ) where T : class
    {
        if (await ReclaimGraphCapacityAsync(deviceId, requested, tryAcquire, cancellationToken) is { } reservation)
        {
            return reservation;
        }
        T? acquired = null;
        await _mediaWork.ReclaimExternalIdleAsync(async token =>
        {
            // An external owner's release can leave its acquisition warm, so reclaim graph capacity again before giving up.
            acquired = await tryAcquire() ?? await ReclaimGraphCapacityAsync(deviceId, requested, tryAcquire, token);
            return acquired is not null;
        }, cancellationToken);
        return acquired;
    }

    private async ValueTask<T?> ReclaimGraphCapacityAsync<T>(
        PhysicalDeviceId deviceId,
        IReadOnlySet<AcquisitionNodeKey> requested,
        Func<ValueTask<T?>> tryAcquire,
        CancellationToken cancellationToken
    ) where T : class
    {
        var attempted = new HashSet<SharedNode>();
        while (FindIdleSubtree(deviceId, requested, attempted) is { } subtree)
        {
            attempted.Add(subtree.Root);
            if (!await RetireSubtreeAsync(subtree.Nodes, cancellationToken))
            {
                continue;
            }
            _logger.LogInformation("Reclaimed idle warm stream {ProducerNodeId} on physical device {PhysicalDeviceId} for a new stream request.",
                subtree.RootKey.NodeId, deviceId);
            if (await tryAcquire() is { } reservation)
            {
                return reservation;
            }
        }
        return null;
    }

    /// <summary>Selects the least recently used acquisition whose whole downstream graph has no consumer, reservation or startup in progress.</summary>
    private IdleSubtree? FindIdleSubtree(PhysicalDeviceId deviceId, IReadOnlySet<AcquisitionNodeKey> requested, HashSet<SharedNode> attempted)
    {
        IdleSubtree? best = null;
        var bestLastUsed = long.MaxValue;
        var transforms = _transforms.ToArray();
        foreach (var (key, root) in _acquisitions)
        {
            if (key.DeviceId != deviceId || requested.Contains(key) || attempted.Contains(root) || !root.TryGetReclaimableState(out var rootIdleSince))
            {
                continue;
            }
            var descendants = transforms
                .Where(pair => GetAcquisition(pair.Key) == key)
                .OrderByDescending(pair => GetDepth(pair.Key))
                .Select(pair => pair.Value)
                .ToArray();
            var lastUsed = rootIdleSince ?? long.MinValue;
            var eligible = true;
            foreach (var node in descendants)
            {
                if (!node.TryGetReclaimableState(out var idleSince))
                {
                    eligible = false;
                    break;
                }
                lastUsed = Math.Max(lastUsed, idleSince ?? long.MinValue);
            }
            if (eligible && (best is null || lastUsed < bestLastUsed))
            {
                best = new IdleSubtree(key, root, [.. descendants, root]);
                bestLastUsed = lastUsed;
            }
        }
        return best;
    }

    /// <summary>Retires leaves before parents; each node re-checks under its own gate, so a joining consumer aborts eviction instead of being interrupted.</summary>
    private static async Task<bool> RetireSubtreeAsync(IReadOnlyList<SharedNode> nodes, CancellationToken cancellationToken)
    {
        foreach (var node in nodes)
        {
            if (!await node.RetireIdleAsync(cancellationToken))
            {
                return false;
            }
        }
        return true;
    }

    private static int GetDepth(GraphNodeKey key) => key is TransformNodeKey transform ? 1 + GetDepth(transform.Parent) : 0;

    private sealed record IdleSubtree(AcquisitionNodeKey RootKey, SharedNode Root, IReadOnlyList<SharedNode> Nodes);

    private sealed class CompositionInputLease(IStreamSessionLease lease) : IPhysicalStreamLease
    {
        /// <inheritdoc />
        public Stream Stream => lease.Stream;

        /// <inheritdoc />
        public string? ContentType => lease.ContentType;

        /// <inheritdoc />
        public ValueTask DisposeAsync() => lease.DisposeAsync();
    }

    private sealed class CompositionSourceLease(IPhysicalStreamLease lease) : IStreamSourceLease
    {
        /// <inheritdoc />
        public Stream Stream => lease.Stream;

        /// <inheritdoc />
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

    /// <summary>Checks that the graph-owned lease can still be transferred to a processor.</summary>
    internal static bool CanStartFromBuffer(IStreamSessionLease lease, object? parent, TimeSpan maximumAge, int minimumBytes) =>
        lease is SessionLease session && (parent is null || ReferenceEquals(session.Parent, parent)) && session.CanStartFromBuffer(maximumAge, minimumBytes);

    /// <summary>Aligns an unclaimed graph reservation without waiting for any additional input.</summary>
    internal static bool TryAlignStartupInput(IStreamSessionLease lease, StreamStartupAlignment alignment, TimeSpan maximumAge) =>
        lease is SessionLease session && session.TryAlignStartupInput(alignment, maximumAge);

    private SharedNode GetOrCreateTransformNode(SharedNode parent, TransformNodeKey key, StreamTransformStage stage, StreamStartupInput? startupInput)
    {
        return _transforms.GetOrAdd(
            key,
            _ => new SharedNode(
                "transform",
                key,
                async lifetime =>
                {
                    var reserved = startupInput?.TryTake(parent, alignment: stage.StartupAlignment);
                    if (startupInput is not null)
                    {
                        _logger.LogDebug("Startup input for {TransformStage}: reused probe-window input {Reused}", key.Transform.Stage, reserved is not null);
                    }
                    IStreamSessionLease? input = reserved ?? await SubscribeNodeAsync(parent, lifetime, _processingStartupGrace);
                    MarkInternal(input);
                    try
                    {
                        if (stage.StartupTransform is { } startup && (stage.StartupAlignment is null || reserved is not null))
                        {
                            var started = await startup.TryStartAsync(input.Stream, lifetime);
                            if (started is not null)
                            {
                                return new CompositeSourceLease(started, input);
                            }
                            var rejected = input;
                            input = null;
                            await rejected.DisposeAsync();
                            input = await SubscribeNodeAsync(parent, lifetime, _processingStartupGrace);
                            MarkInternal(input);
                        }
                        var output = await stage.Transform.StartAsync(input.Stream, lifetime);
                        return new CompositeSourceLease(output, input);
                    }
                    catch
                    {
                        if (input is not null)
                        {
                            await input.DisposeAsync();
                        }
                        throw;
                    }
                },
                _logger,
                _timeProvider,
                completed =>
                {
                    RecordTermination(completed);
                    _transforms.TryRemove(new KeyValuePair<TransformNodeKey, SharedNode>(key, completed));
                },
                _buffers,
                _mediaWork));
    }

    /// <summary>Records that a child transform, not an external consumer, owns this parent subscription.</summary>
    private static void MarkInternal(IStreamSessionLease lease)
    {
        if (lease is SessionLease session)
        {
            session.Parent.MarkInternal(session.SubscriberId);
        }
    }

    private static async ValueTask<IStreamSessionLease> SubscribeNodeAsync(SharedNode node, CancellationToken cancellationToken, TimeSpan startupGrace = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!node.TrySubscribe(TimeSpan.Zero, out var lease, startupGrace))
        {
            throw new SharedParentStoppedException();
        }
        try
        {
            await node.Started.WaitAsync(cancellationToken);
            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    private void RecordTermination(SharedNode node)
    {
        if (node.Termination is not { } termination)
        {
            return;
        }
        _terminations.Enqueue(termination);
        while (_terminations.Count > 64)
        {
            _terminations.TryDequeue(out _);
        }
    }

    private void RemoveAcquisitionNode(AcquisitionNodeKey key, SharedNode node)
    {
        _acquisitions.TryRemove(new KeyValuePair<AcquisitionNodeKey, SharedNode>(key, node));
        foreach (var metadataKey in _metadata.Keys.Where(candidate => ReferenceEquals(candidate.Node, node)))
        {
            _metadata.TryRemove(metadataKey, out _);
        }
    }

    private static void ValidateDescriptor(StreamAcquisitionDescriptor descriptor)
    {
        if (descriptor.AcquisitionKey.ChannelId.PhysicalDeviceId != descriptor.DeviceId)
        {
            throw new ArgumentException("The acquisition channel must belong to the requested physical device.", nameof(descriptor));
        }
    }

    private void ThrowIfStopping()
    {
        if (_isStopping)
        {
            throw new ObjectDisposedException(nameof(StreamingSessionGraph), "The streaming session graph is shutting down.");
        }
    }

    private abstract record GraphNodeKey
    {
        /// <summary>Gets the node ID.</summary>
        public string NodeId
        {
            get
            {
                var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(ToString()));
                return Convert.ToHexString(bytes.AsSpan(0, 12)).ToLowerInvariant();
            }
        }
    }

    private sealed record AcquisitionNodeKey(PhysicalDeviceId DeviceId, PhysicalAcquisitionKey AcquisitionKey, Guid RuntimeId) : GraphNodeKey
    {
        /// <summary>Creates the acquisition node key.</summary>
        /// <param name="descriptor">The descriptor value.</param>
        /// <returns>The operation's result.</returns>
        public static AcquisitionNodeKey Create(StreamAcquisitionDescriptor descriptor) =>
            new(descriptor.DeviceId, descriptor.AcquisitionKey, StreamAcquisitionDescriptor.GetRuntimeId(descriptor.Runtime));

        /// <inheritdoc />
        public override string ToString() =>
            $"{DeviceId}:{AcquisitionKey.ChannelId.ProviderKey}:{AcquisitionKey.TuneKey}{(RuntimeId == Guid.Empty ? "" : $":{RuntimeId:N}")}";
    }

    private sealed record TransformNodeKey(GraphNodeKey Parent, StreamTransformKey Transform) : GraphNodeKey
    {
        /// <inheritdoc />
        public override string ToString() => $"{Parent}>{Transform.Stage}:{Transform.SettingsKey}";
    }

    private sealed record AcquisitionMetadataKey(AcquisitionNodeKey Acquisition, string MetadataKey, SharedNode Node);

    private sealed record AcquisitionMetadataSnapshot(object Value, DateTimeOffset ObservedAtUtc, bool RefreshAttempted);

    private sealed record AcquisitionMetadataValue<T>(T Value, DateTimeOffset ObservedAtUtc, bool RefreshAttempted);

    private sealed class SharedParentStoppedException() : IOException("The shared parent stream stopped before the transform could subscribe.");

    private sealed class SharedNode
    {
        private readonly string _kind;
        private readonly GraphNodeKey _key;
        private readonly Func<CancellationToken, ValueTask<IStreamSourceLease>> _sourceFactory;
        private readonly ILogger _logger;
        private readonly TimeProvider _timeProvider;
        private readonly Action<SharedNode> _onCompleted;
        private readonly StreamBufferBudget _buffers;
        private readonly IMediaWorkAdmission _mediaWork;
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Subscriber> _subscribers = [];
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _lifetimeToken;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _runTask;
        private CancellationTokenSource? _warmCancellation;
        private TimeSpan _idleRetention;
        private int _reservations;
        private bool _warmExpired;
        private long _idleSince;
        private long _totalSubscriptions;
        private bool _completed;
        private VideoEncodingSnapshot? _videoEncoding;
        private StreamProcessingSnapshot? _processing;
        private IReadOnlyList<string> _resourceIds = [];
        private IStreamSourceLease? _source;
        private readonly IReadOnlyList<string> _parentNodeIds;
        private StreamBitRateSampler? _bitRates;
        private readonly string? _traceParent = System.Diagnostics.Activity.Current?.Id;

        /// <summary>Gets a terminal reason only for unexpected completion.</summary>
        public StreamTermination? Termination { get; private set; }

        /// <summary>Initializes the shared node.</summary>
        /// <param name="kind">The kind value.</param>
        /// <param name="key">The key value.</param>
        /// <param name="sourceFactory">The source factory value.</param>
        /// <param name="logger">The logger value.</param>
        /// <param name="timeProvider">The time provider value.</param>
        /// <param name="onCompleted">The on completed value.</param>
        /// <param name="buffers">The buffers value.</param>
        /// <param name="mediaWork">The media work value.</param>
        /// <param name="parentNodeIds">Declared source parents for a multi-source composition.</param>
        public SharedNode(
            string kind,
            GraphNodeKey key,
            Func<CancellationToken, ValueTask<IStreamSourceLease>> sourceFactory,
            ILogger logger,
            TimeProvider timeProvider,
            Action<SharedNode> onCompleted,
            StreamBufferBudget buffers,
            IMediaWorkAdmission mediaWork,
            IReadOnlyList<string>? parentNodeIds = null
        )
        {
            _kind = kind;
            _key = key;
            _sourceFactory = sourceFactory;
            _logger = logger;
            _timeProvider = timeProvider;
            _onCompleted = onCompleted;
            _buffers = buffers;
            _mediaWork = mediaWork;
            _parentNodeIds = parentNodeIds ?? [];
            _lifetimeToken = _lifetime.Token;
        }

        /// <summary>Gets the producer lifetime, including after its cancellation source is disposed.</summary>
        public CancellationToken LifetimeToken => _lifetimeToken;

        /// <summary>Gets the completion.</summary>
        public Task Completion => _runTask ?? Task.CompletedTask;

        /// <summary>Gets the started.</summary>
        public Task Started => _started.Task;

        /// <summary>Gets whether a new consumer can join this node before cleanup starts.</summary>
        public bool CanSubscribe
        {
            get
            {
                lock (_gate)
                {
                    return !_completed;
                }
            }
        }

        /// <summary>Sets the source's independent idle policy, including when a direct viewer is its last consumer.</summary>
        public void SetIdleRetention(TimeSpan retention)
        {
            lock (_gate)
            {
                _idleRetention = retention;
            }
        }

        /// <summary>Protects a requested source during admission without creating an unread media subscription or renewing its idle deadline.</summary>
        public IAsyncDisposable? TryReserve()
        {
            lock (_gate)
            {
                if (_completed)
                {
                    return null;
                }
                _reservations++;
                return new IdleReservation(this);
            }
        }

        private async ValueTask ReleaseReservationAsync()
        {
            Task? completion = null;
            lock (_gate)
            {
                if (--_reservations == 0 && _subscribers.Count == 0 && _warmExpired)
                {
                    Stop();
                    completion = Completion;
                }
            }
            if (completion is not null)
            {
                await completion;
            }
        }

        /// <summary>Attempts to subscribe.</summary>
        /// <param name="keepWarmPeriod">The keep warm period value.</param>
        /// <param name="lease">The lease value.</param>
        /// <param name="startupGrace">One-time input age grace for a transform's discovery and initial buffered-media drain.</param>
        /// <returns>The operation's result.</returns>
        public bool TrySubscribe(TimeSpan keepWarmPeriod, out IStreamSessionLease lease, TimeSpan startupGrace = default)
        {
            var id = Guid.NewGuid();
            lock (_gate)
            {
                if (_completed)
                {
                    lease = null!;
                    return false;
                }
                CancelWarmExpiration();
                var subscription = _buffers.Subscribe(eviction => _ = RemoveEvictedSubscriberAsync(id, eviction), startupGrace);
                _subscribers.Add(id, new Subscriber(subscription, keepWarmPeriod));
                _totalSubscriptions++;
                _runTask ??= Task.Run(RunAsync);
                lease = new SessionLease(this, _key.NodeId, id, subscription, () => RemoveSubscriberAsync(id));
            }
            return true;
        }

        /// <summary>Marks a subscription as owned by a child graph transform rather than an external consumer.</summary>
        /// <param name="id">The subscription identity.</param>
        public void MarkInternal(Guid id)
        {
            lock (_gate)
            {
                if (_subscribers.TryGetValue(id, out var subscriber))
                {
                    _subscribers[id] = subscriber with { Internal = true };
                }
            }
        }

        /// <summary>Captures whether capacity reclamation may retire this node once its graph-owned children stop.</summary>
        /// <param name="idleSince">The timestamp when a warm node lost its last consumer; otherwise <see langword="null"/>.</param>
        /// <returns>
        /// Whether the node is completed, or has no reservation or external consumer and is either warm or only feeds child transforms.
        /// </returns>
        public bool TryGetReclaimableState(out long? idleSince)
        {
            lock (_gate)
            {
                idleSince = null;
                if (_completed)
                {
                    return true;
                }
                if (_reservations != 0)
                {
                    return false;
                }
                if (_subscribers.Count == 0)
                {
                    if (_warmCancellation is null)
                    {
                        return false;
                    }
                    idleSince = _idleSince;
                    return true;
                }
                foreach (var subscriber in _subscribers.Values)
                {
                    if (!subscriber.Internal)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        /// <summary>Gets diagnostics.</summary>
        /// <returns>The operation's result.</returns>
        public StreamNodeDiagnostics GetDiagnostics()
        {
            lock (_gate)
            {
                return new StreamNodeDiagnostics(
                    _kind,
                    _key.ToString(),
                    _subscribers.Count,
                    _runTask is { IsCompleted: false },
                    _warmCancellation is not null,
                    _totalSubscriptions)
                {
                    NodeId = _key.NodeId,
                    ParentNodeId = (_key as TransformNodeKey)?.Parent.NodeId,
                    ParentNodeIds = _parentNodeIds,
                    PhysicalDeviceId = (_key as AcquisitionNodeKey)?.DeviceId,
                    SourceChannelId = (_key as AcquisitionNodeKey)?.AcquisitionKey.ChannelId,
                    Stage = (_key as TransformNodeKey)?.Transform.Stage,
                    VideoEncoding = _videoEncoding,
                    Processing = _processing,
                    ResourceIds = _source?.ResourceIds ?? _resourceIds,
                    BitRates = _bitRates?.GetSnapshot()
                };
            }
        }

        /// <summary>Stops the shared node.</summary>
        public void Stop()
        {
            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }
                _completed = true;
                CancelWarmExpiration();
                foreach (var subscriber in _subscribers.Values)
                {
                    _buffers.Complete(subscriber.Subscription, discard: true);
                }
                _subscribers.Clear();
                _lifetime.Cancel();
            }
        }

        /// <summary>Retires an unreserved idle producer and awaits release of its physical resources.</summary>
        public async Task<bool> RetireIdleAsync(CancellationToken cancellationToken)
        {
            Task completion;
            lock (_gate)
            {
                if (_reservations != 0 || !_completed && (_warmCancellation is null || _subscribers.Count != 0))
                {
                    return false;
                }
                Stop();
                completion = Completion;
            }
            await completion.WaitAsync(cancellationToken);
            return true;
        }

        private async Task RunAsync()
        {
            using var operation = Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Begin("producer", _traceParent, _lifetimeToken);
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Producers.Add(1);
            Exception? failure = null;
            byte[]? buffer = null;
            try
            {
                await using var reservation = await _mediaWork.AcquireAsync(MediaWorkKind.Producer, RetireIdleAsync, MediaWorkOwner.SessionGraph, _lifetime.Token);
                await using var source = await _sourceFactory(_lifetime.Token);
                lock (_gate)
                {
                    _videoEncoding = source.VideoEncoding;
                    _processing = source.Processing;
                    _resourceIds = source.ResourceIds;
                    _source = source;
                    var contentType = source.ContentType?.Split(';')[0].Trim();
                    _bitRates = new(_timeProvider, string.Equals(contentType, "video/mp2t", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(contentType, "video/mpeg", StringComparison.OrdinalIgnoreCase));
                }
                _started.TrySetResult();
                buffer = _buffers.PayloadPool.Rent(BufferSize);
                var observedBytes = false;
                while (!_lifetime.IsCancellationRequested)
                {
                    var count = await source.Stream.ReadAsync(buffer.AsMemory(0, BufferSize), _lifetime.Token);
                    if (count == 0)
                    {
                        if (!_lifetime.IsCancellationRequested)
                        {
                            Termination = new(_key.NodeId, _kind, "source_eof", _timeProvider.GetUtcNow(), System.Diagnostics.Activity.Current?.TraceId.ToString());
                            _logger.LogWarning("Shared {StreamKind} producer {ProducerNodeId} ended: source_eof. Clients must reconnect; no source is spliced into this stream.", _kind, _key.NodeId);
                        }
                        break;
                    }
                    if (!observedBytes)
                    {
                        observedBytes = true;
                        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                        var stage = _kind is "acquisition" or "composition" ? "acquisition_first_bytes" : "transform_first_bytes";
                        Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Record(stage, "success", elapsed);
                        _logger.LogDebug("Shared {StreamKind} producer {ProducerNodeId} supplied first bytes after {ElapsedMs:F0} ms.",
                            _kind, _key.NodeId, elapsed.TotalMilliseconds);
                    }
                    _bitRates.Observe(buffer.AsSpan(0, count));
                    if (count == BufferSize)
                    {
                        var payload = buffer;
                        buffer = null;
                        Broadcast(payload, count, transfer: true);
                        buffer = _buffers.PayloadPool.Rent(BufferSize);
                    }
                    else
                    {
                        Broadcast(buffer, count, transfer: false);
                    }
                }
            }
            catch (Exception ex) when (_lifetime.IsCancellationRequested && ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                operation.Cancel();
                _started.TrySetCanceled(_lifetime.Token);
            }
            catch (Exception ex)
            {
                failure = ex;
                Termination = new(_key.NodeId, _kind, "source_failure", _timeProvider.GetUtcNow(), System.Diagnostics.Activity.Current?.TraceId.ToString());
                _started.TrySetException(ex);
                _logger.LogWarning(ex, "Shared stream {StreamKind} node {StreamKey} stopped unexpectedly", _kind, _key);
            }
            finally
            {
                if (buffer is not null)
                {
                    _buffers.PayloadPool.Return(buffer);
                }
                if (Termination is not null)
                {
                    Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.SourceLosses.Add(1);
                }
                Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Producers.Add(-1);
                CompleteSubscribers(failure);
                _onCompleted(this);
                _lifetime.Dispose();
            }
        }

        private void Broadcast(byte[] buffer, int count, bool transfer)
        {
            lock (_gate)
            {
                var subscribers = _subscribers.Values.Select(subscriber => subscriber.Subscription);
                if (transfer)
                {
                    _buffers.PublishRented(buffer, count, subscribers);
                }
                else
                {
                    _buffers.PublishCopy(buffer.AsSpan(0, count), subscribers);
                }
            }
        }

        private async Task RemoveEvictedSubscriberAsync(Guid id, StreamBufferBudget.Eviction eviction)
        {
            _logger.LogWarning(
                "Evicting subscriber {SubscriberId} from shared {StreamKind} producer {ProducerNodeId}: {BufferLimit}. " +
                "Queued {QueuedBytes} bytes in {QueuedEntries} entries, oldest {OldestUnreadAgeMs} ms; graph {GraphBufferedBytes} payload bytes in {GraphQueuedCapacityBytes} bytes of storage. " +
                "Limits: subscriber {SubscriberLimitBytes} bytes, graph {GraphLimitBytes} bytes, age {MaximumUnreadAgeMs} ms. " +
                "One-time startup grace {StartupGraceMs} ms, elapsed {StartupAgeMs} ms.",
                id, _kind, _key.NodeId, eviction.Reason, eviction.QueuedBytes, eviction.QueuedEntries, eviction.OldestAge.TotalMilliseconds,
                eviction.GraphBytes, eviction.GraphCapacity, eviction.SubscriberLimit, eviction.GraphLimit, eviction.MaximumAge.TotalMilliseconds,
                eviction.StartupGrace.TotalMilliseconds, eviction.StartupAge.TotalMilliseconds);
            try
            {
                await RemoveSubscriberAsync(id);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Could not finish cleanup of an evicted shared-stream consumer.");
            }
        }

        private async ValueTask RemoveSubscriberAsync(Guid id)
        {
            Task? completion = null;
            lock (_gate)
            {
                var keepWarmPeriod = TimeSpan.Zero;
                if (_subscribers.Remove(id, out var subscriber))
                {
                    keepWarmPeriod = subscriber.KeepWarmPeriod;
                    _buffers.Complete(subscriber.Subscription, discard: true);
                }
                completion = BeginIdle(keepWarmPeriod);
            }
            if (completion is not null)
            {
                await completion;
            }
        }

        private void CompleteSubscribers(Exception? failure)
        {
            lock (_gate)
            {
                _completed = true;
                CancelWarmExpiration();
                foreach (var subscriber in _subscribers.Values)
                {
                    _buffers.Complete(subscriber.Subscription, failure);
                }
                _subscribers.Clear();
            }
        }

        private Task? BeginIdle(TimeSpan keepWarmPeriod)
        {
            if (_subscribers.Count != 0 || _completed || _warmCancellation is not null || _warmExpired)
            {
                return null;
            }
            if (_started.Task.IsCompletedSuccessfully && _idleRetention > keepWarmPeriod)
            {
                keepWarmPeriod = _idleRetention;
            }
            if (keepWarmPeriod <= TimeSpan.Zero)
            {
                if (_reservations != 0)
                {
                    _warmExpired = true;
                    return null;
                }
                _completed = true;
                _lifetime.Cancel();
                return _runTask;
            }

            var expiration = new CancellationTokenSource();
            _warmCancellation = expiration;
            _idleSince = _timeProvider.GetTimestamp();
            Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.WarmProducers.Add(1);
            _ = ExpireWarmAsync(expiration, keepWarmPeriod);
            return null;
        }

        private async Task ExpireWarmAsync(CancellationTokenSource expiration, TimeSpan keepWarmPeriod)
        {
            try
            {
                await Task.Delay(keepWarmPeriod, _timeProvider, expiration.Token);
                lock (_gate)
                {
                    if (!ReferenceEquals(_warmCancellation, expiration) || _subscribers.Count != 0 || _completed)
                    {
                        return;
                    }
                    if (_reservations != 0)
                    {
                        _warmCancellation = null;
                        Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.WarmProducers.Add(-1);
                        _warmExpired = true;
                        return;
                    }
                    _warmCancellation = null;
                    Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.WarmProducers.Add(-1);
                    _completed = true;
                    _lifetime.Cancel();
                }
            }
            catch (OperationCanceledException) when (expiration.IsCancellationRequested)
            {
            }
            finally
            {
                expiration.Dispose();
            }
        }

        private void CancelWarmExpiration()
        {
            _warmExpired = false;
            var expiration = _warmCancellation;
            _warmCancellation = null;
            if (expiration is not null)
            {
                Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.WarmProducers.Add(-1);
            }
            expiration?.Cancel();
        }

        private sealed record Subscriber(StreamBufferBudget.Subscription Subscription, TimeSpan KeepWarmPeriod)
        {
            /// <summary>Gets whether a child graph transform owns this subscription.</summary>
            public bool Internal { get; init; }
        }

        private sealed class IdleReservation(SharedNode owner) : IAsyncDisposable
        {
            private SharedNode? _owner = owner;

            /// <inheritdoc />
            public ValueTask DisposeAsync() => Interlocked.Exchange(ref _owner, null)?.ReleaseReservationAsync() ?? ValueTask.CompletedTask;
        }
    }

    private sealed class SessionLease : IStreamSessionLease
    {
        private readonly SubscriptionStream _stream;

        /// <summary>Initializes the session lease.</summary>
        /// <param name="parent">Exact shared node generation serving the lease.</param>
        /// <param name="producerNodeId">The producer node ID value.</param>
        /// <param name="subscriberId">The subscription identity within the parent node.</param>
        /// <param name="reader">The reader value.</param>
        /// <param name="unsubscribe">The unsubscribe value.</param>
        public SessionLease(SharedNode parent, string producerNodeId, Guid subscriberId, StreamBufferBudget.Subscription reader, Func<ValueTask> unsubscribe)
        {
            Parent = parent;
            SubscriberId = subscriberId;
            SessionId = StreamSessionId.New();
            ProducerNodeId = producerNodeId;
            _stream = new SubscriptionStream(reader, unsubscribe);
        }

        /// <summary>Gets the exact shared node generation serving the lease.</summary>
        public SharedNode Parent { get; }

        /// <summary>Gets the subscription identity within the parent node.</summary>
        public Guid SubscriberId { get; }

        /// <summary>Gets the session ID.</summary>
        public StreamSessionId SessionId { get; }

        /// <summary>Gets the producer node ID.</summary>
        public string ProducerNodeId { get; }

        /// <summary>Gets the stream.</summary>
        public Stream Stream => _stream;

        /// <summary>Gets the content type.</summary>
        public string? ContentType => null;

        /// <summary>Checks whether the subscription can still be transferred as startup input.</summary>
        public bool CanStartFromBuffer(TimeSpan maximumAge, int minimumBytes) => _stream.CanStartFromBuffer(maximumAge, minimumBytes);

        /// <summary>Aligns the reserved reader to a verified offset, keeping subsequent input contiguous.</summary>
        public bool TryAlignStartupInput(StreamStartupAlignment alignment, TimeSpan maximumAge) => _stream.TryAlignStartupInput(alignment, maximumAge);

        /// <inheritdoc />
        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }

    private sealed class CompositeSourceLease : IStreamSourceLease
    {
        private IAsyncDisposable? _sourceOwner;
        private IAsyncDisposable? _parentOwner;

        /// <summary>Initializes the composite source lease.</summary>
        /// <param name="source">The source value.</param>
        /// <param name="parentOwner">The parent owner value.</param>
        public CompositeSourceLease(IStreamSourceLease source, IAsyncDisposable parentOwner)
        {
            Stream = source.Stream;
            ContentType = source.ContentType;
            VideoEncoding = source.VideoEncoding;
            Processing = source.Processing;
            ResourceIds = source.ResourceIds;
            _sourceOwner = source;
            _parentOwner = parentOwner;
        }

        /// <summary>Gets the stream.</summary>
        public Stream Stream { get; }

        /// <summary>Gets the content type.</summary>
        public string? ContentType { get; }

        /// <inheritdoc />
        public VideoEncodingSnapshot? VideoEncoding { get; }

        /// <inheritdoc />
        public StreamProcessingSnapshot? Processing { get; }

        /// <inheritdoc />
        public IReadOnlyList<string> ResourceIds { get; }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            var source = Interlocked.Exchange(ref _sourceOwner, null);
            var parent = Interlocked.Exchange(ref _parentOwner, null);
            Exception? sourceFailure = null;
            if (source is not null)
            {
                try
                {
                    await source.DisposeAsync();
                }
                catch (Exception exception)
                {
                    sourceFailure = exception;
                }
            }
            Exception? parentFailure = null;
            if (parent is not null)
            {
                try
                {
                    await parent.DisposeAsync();
                }
                catch (Exception exception)
                {
                    parentFailure = exception;
                }
            }

            if (sourceFailure is not null && parentFailure is not null)
            {
                throw new AggregateException(sourceFailure, parentFailure);
            }
            if (sourceFailure is not null)
            {
                ExceptionDispatchInfo.Capture(sourceFailure).Throw();
            }
            if (parentFailure is not null)
            {
                ExceptionDispatchInfo.Capture(parentFailure).Throw();
            }
        }
    }

    private sealed class SubscriptionStream : Stream
    {
        private readonly StreamBufferBudget.Subscription _reader;
        private Func<ValueTask>? _unsubscribe;

        /// <summary>Initializes the subscription stream.</summary>
        /// <param name="reader">The reader value.</param>
        /// <param name="unsubscribe">The unsubscribe value.</param>
        public SubscriptionStream(StreamBufferBudget.Subscription reader, Func<ValueTask> unsubscribe)
        {
            _reader = reader;
            _unsubscribe = unsubscribe;
        }

        /// <summary>Checks whether the subscription still has usable startup input.</summary>
        public bool CanStartFromBuffer(TimeSpan maximumAge, int minimumBytes) => _unsubscribe is not null && _reader.CanStartFromBuffer(maximumAge, minimumBytes);

        /// <summary>Checks an exclusively reserved reader before discarding bytes outside its verified prefix.</summary>
        public bool TryAlignStartupInput(StreamStartupAlignment alignment, TimeSpan maximumAge)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(alignment.MaximumBytes);
            var buffer = ArrayPool<byte>.Shared.Rent(alignment.MaximumBytes);
            try
            {
                var count = _reader.CopyStartupPrefix(buffer.AsSpan(0, alignment.MaximumBytes), maximumAge);
                return count > 0 && alignment.FindOffset(buffer.AsMemory(0, count)) is { } offset &&
                    (uint)offset < (uint)count && _reader.TryAlignStartupPrefix(offset, maximumAge);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <inheritdoc />
        public override bool CanRead => _unsubscribe is not null;
        /// <inheritdoc />
        public override bool CanSeek => false;
        /// <inheritdoc />
        public override bool CanWrite => false;
        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        /// <inheritdoc />
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_unsubscribe is null, this);
            return await _reader.ReadAsync(buffer, cancellationToken);
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                var unsubscribe = Interlocked.Exchange(ref _unsubscribe, null);
                _reader.Close();
                unsubscribe?.Invoke().AsTask().GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }

        /// <inheritdoc />
        public override async ValueTask DisposeAsync()
        {
            var unsubscribe = Interlocked.Exchange(ref _unsubscribe, null);
            _reader.Close();
            if (unsubscribe is not null)
            {
                await unsubscribe();
            }
            GC.SuppressFinalize(this);
        }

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

/// <summary>
/// Indicates that a physical source cannot start because all capacity is occupied.
/// </summary>
public sealed class StreamCapacityExceededException : Exception
{
    /// <summary>Initializes the capacity exception.</summary>
    public StreamCapacityExceededException(PhysicalDeviceId deviceId, PhysicalTunerCapacity capacity)
        : base($"Physical device {deviceId} has no available tuner capacity ({capacity.TunerCount?.ToString() ?? "unbounded"} configured).")
    {
        DeviceId = deviceId;
    }

    /// <summary>Gets the exhausted physical device.</summary>
    public PhysicalDeviceId DeviceId { get; }
}
