using System.Text.Json;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Core.Hosting.Streaming;

/// <summary>
/// Adapts URI-based streaming callers to the provider-neutral Core session graph.
/// </summary>
public interface ITunerStreamMultiplexer : ISharedStreamShutdown
{
    /// <summary>Subscribes within one overall source-acquisition deadline, dividing time among remaining candidates without limiting established stream lifetime.</summary>
    ValueTask<ResolvedTunerStream> SubscribeFirstAvailableAsync(ResolvedStreamingRoute route, CancellationToken cancellationToken);

    /// <summary>Subscribes to a provider-owned acquisition, optionally granting bounded startup grace to a processing input.</summary>
    ValueTask<Stream> SubscribeAsync(StreamAcquisitionDescriptor descriptor, StreamAcquisitionFactory acquisitionFactory, CancellationToken cancellationToken, bool processingInput = false);

}

/// <summary>Owns a subscription and identifies the exact physical candidate that produced it.</summary>
public sealed class ResolvedTunerStream(ResolvedStreamingCandidate candidate, Stream stream) : IAsyncDisposable
{
    /// <summary>Gets the selected physical candidate.</summary>
    public ResolvedStreamingCandidate Candidate { get; } = candidate;

    /// <summary>Gets the selected shared source stream.</summary>
    public Stream Stream { get; } = stream;

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

/// <summary>
/// Exposes optional shared progressive source normalization.
/// </summary>
public interface IEffectiveTunerStreamMultiplexer
{
    /// <summary>Subscribes to an effective provider-owned source, optionally granting bounded startup grace to a processing input.</summary>
    ValueTask<Stream> SubscribeEffectiveAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string sourceName,
        MediaProbeResult source,
        PhysicalTranscodeProfile physicalProfile,
        LineupSettings settings,
        CancellationToken cancellationToken,
        bool processingInput = false
    );

    /// <summary>Subscribes to a shared MPEG-TS output built from the effective physical source.</summary>
    ValueTask<Stream> SubscribeMpegTsAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string sourceName,
        MediaProbeResult source,
        PhysicalTranscodeProfile physicalProfile,
        VirtualTranscodeProfile virtualProfile,
        LineupSettings settings,
        TimeSpan keepWarmPeriod,
        CancellationToken cancellationToken
    );

    /// <summary>Returns metadata describing the effective source.</summary>
    MediaProbeResult GetEffectiveSource(MediaProbeResult source, PhysicalTranscodeProfile physicalProfile);
}

/// <summary>Exposes the producer graph node associated with a hosted stream wrapper.</summary>
public interface IStreamProducerCorrelation
{
    /// <summary>Gets the producer graph node identifier.</summary>
    string ProducerNodeId { get; }
}

/// <summary>
/// Uses the Core session graph for acquisition and transform sharing.
/// </summary>
public sealed class TunerStreamMultiplexer : ITunerStreamMultiplexer, IEffectiveTunerStreamMultiplexer
{
    private readonly IStreamingSessionGraph _graph;
    private readonly IMediaProcessFactory _processFactory;
    private readonly ILogger<TunerStreamMultiplexer> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly StreamingResourceOptions _resources;

    /// <summary>Initializes the Core graph adapter.</summary>
    public TunerStreamMultiplexer(IStreamingSessionGraph graph, IMediaProcessFactory processFactory, ILogger<TunerStreamMultiplexer> logger)
        : this(graph, processFactory, logger, TimeProvider.System)
    {
    }

    /// <summary>Initializes the graph adapter with a clock for physical acquisition deadlines.</summary>
    public TunerStreamMultiplexer(IStreamingSessionGraph graph, IMediaProcessFactory processFactory, ILogger<TunerStreamMultiplexer> logger, TimeProvider timeProvider, StreamingResourceOptions? resources = null)
    {
        _graph = graph;
        _processFactory = processFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _resources = resources ?? new();
        _resources.Validate();
    }

    /// <summary>Executes subscribe first available asynchronously.</summary>
    /// <param name="route">The route value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<ResolvedTunerStream> SubscribeFirstAvailableAsync(ResolvedStreamingRoute route, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        using var operation = Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Begin("acquisition", cancellationToken: cancellationToken);
        var failures = new List<Exception>();
        var candidateFailures = new List<StreamAcquisitionCandidateFailure>();
        var allowance = TimeSpan.FromSeconds(_resources.AcquisitionTimeoutSeconds);
        var started = _timeProvider.GetTimestamp();
        using var overallDeadline = new CancellationTokenSource(allowance, _timeProvider);
        var candidates = OrderCandidates(route);
        for (var index = 0; index < candidates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = candidates[index];
            var remaining = allowance - _timeProvider.GetElapsedTime(started);
            if (overallDeadline.IsCancellationRequested || remaining <= TimeSpan.Zero)
            {
                candidateFailures.Add(CreateCandidateFailure(candidate, PhysicalStreamFailureCategory.Unavailable, "source_acquisition_timeout", "The overall source acquisition deadline was exhausted.", true));
                failures.Add(new TimeoutException("The overall source acquisition deadline was exhausted."));
                break;
            }
            var slice = TimeSpan.FromTicks(Math.Max(1, remaining.Ticks / (candidates.Count - index)));
            using var deadline = new CancellationTokenSource(slice, _timeProvider);
            using var acquisition = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, overallDeadline.Token);
            using var attempt = Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Begin("source_candidate");
            try
            {
                var stream = await SubscribeAsync(candidate.Acquisition, candidate.OpenAsync, acquisition.Token);
                if (!ReferenceEquals(candidate, route.Candidates[0]))
                {
                    Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Fallbacks.Add(1);
                }
                operation.Succeed();
                attempt.Succeed();
                return new ResolvedTunerStream(candidate, stream);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                operation.Cancel();
                attempt.Cancel();
                throw;
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested || overallDeadline.IsCancellationRequested)
            {
                var message = $"The physical source did not complete stream acquisition within its {slice.TotalSeconds:0.###}-second allowance.";
                failures.Add(new TimeoutException(message, exception));
                candidateFailures.Add(CreateCandidateFailure(
                    candidate,
                    PhysicalStreamFailureCategory.Unavailable,
                    "source_acquisition_timeout",
                    message,
                    retryable: true));
                _logger.LogWarning("Physical stream acquisition timed out for device {PhysicalDeviceId}, channel {SourceChannelId}", candidate.Acquisition.DeviceId, candidate.SourceChannelId);
            }
            catch (MediaResourceLimitException)
            {
                throw;
            }
            catch (StreamCapacityExceededException exception)
            {
                failures.Add(exception);
                candidateFailures.Add(new StreamAcquisitionCandidateFailure
                {
                    DeviceId = candidate.SourceChannelId.PhysicalDeviceId,
                    ChannelId = candidate.SourceChannelId,
                    Category = PhysicalStreamFailureCategory.Capacity,
                    Code = "source_capacity_exceeded",
                    Message = "The physical source has no available tuner capacity.",
                    Retryable = true
                });
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or KeyNotFoundException)
            {
                failures.Add(exception);
                candidateFailures.Add(CreateCandidateFailure(candidate, exception));
            }
        }

        throw StreamAcquisitionException.Create(candidateFailures, failures);
    }

    /// <summary>Keeps source priority unless the route prefers candidates that can start without reclaiming idle warm streams.</summary>
    private IReadOnlyList<ResolvedStreamingCandidate> OrderCandidates(ResolvedStreamingRoute route)
    {
        if (route.CapacityPressurePolicy != CapacityPressurePolicy.PreferAvailableCapacity || route.Candidates.Count < 2)
        {
            return route.Candidates;
        }
        var ordered = route.Candidates.OrderBy(candidate => _graph.CanAcquireWithoutReclaim(candidate.Acquisition) ? 0 : 1).ToArray();
        if (!ReferenceEquals(ordered[0], route.Candidates[0]))
        {
            _logger.LogDebug("Preferring source {SourceChannelId} with available capacity over preferred source {PreferredSourceChannelId}.",
                ordered[0].SourceChannelId, route.Candidates[0].SourceChannelId);
        }
        return ordered;
    }

    /// <summary>Executes subscribe asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <param name="processingInput">Whether this subscription feeds a processor requiring bounded startup buffering.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<Stream> SubscribeAsync(StreamAcquisitionDescriptor descriptor, StreamAcquisitionFactory acquisitionFactory, CancellationToken cancellationToken, bool processingInput = false)
    {
        var lease = processingInput
            ? await _graph.AcquirePipelineAsync(descriptor, acquisitionFactory, [], TimeSpan.Zero, cancellationToken, processingInput: true)
            : await _graph.AcquireAsync(descriptor, acquisitionFactory, cancellationToken);
        return new SessionOwnedStream(lease);
    }

    /// <summary>Reserves bounded, contiguous startup input from the selected acquisition without changing its existing subscription.</summary>
    public async ValueTask<StreamStartupInput> ReserveStartupInputAsync(ResolvedStreamingCandidate candidate, TimeSpan maximumAge, CancellationToken cancellationToken)
    {
        var lease = await _graph.AcquirePipelineAsync(candidate.Acquisition, candidate.OpenAsync, [], TimeSpan.Zero, cancellationToken, processingInput: true);
        return new StreamStartupInput(lease, maximumAge);
    }

    private static StreamAcquisitionCandidateFailure CreateCandidateFailure(ResolvedStreamingCandidate candidate, Exception exception)
    {
        if (exception is PhysicalStreamAcquisitionException physicalFailure)
        {
            return new StreamAcquisitionCandidateFailure
            {
                DeviceId = physicalFailure.DeviceId,
                ChannelId = physicalFailure.ChannelId,
                Category = physicalFailure.Category,
                Code = physicalFailure.Code,
                Message = physicalFailure.Message,
                Retryable = physicalFailure.Retryable
            };
        }

        return exception switch
        {
            KeyNotFoundException => CreateCandidateFailure(
                candidate,
                PhysicalStreamFailureCategory.NotFound,
                "source_not_found",
                "The physical source channel is no longer available.",
                retryable: false),
            InvalidDataException or InvalidOperationException => CreateCandidateFailure(
                candidate,
                PhysicalStreamFailureCategory.Error,
                "source_error",
                "The physical source returned invalid media or could not initialize stream processing.",
                retryable: false),
            HttpRequestException { StatusCode: { } status } => CreateCandidateFailure(
                candidate,
                PhysicalStreamFailureCategory.Error,
                "source_http_error",
                $"The physical source returned HTTP {(int)status}.",
                retryable: true),
            HttpRequestException => CreateCandidateFailure(
                candidate,
                PhysicalStreamFailureCategory.Unavailable,
                "source_unavailable",
                "The physical source could not be reached.",
                retryable: true),
            _ => CreateCandidateFailure(
                candidate,
                PhysicalStreamFailureCategory.Unavailable,
                "source_unavailable",
                "The physical source could not be opened.",
                retryable: true)
        };
    }

    private static StreamAcquisitionCandidateFailure CreateCandidateFailure(ResolvedStreamingCandidate candidate, PhysicalStreamFailureCategory category, string code, string message, bool retryable) =>
        new()
        {
            DeviceId = candidate.SourceChannelId.PhysicalDeviceId,
            ChannelId = candidate.SourceChannelId,
            Category = category,
            Code = code,
            Message = message,
            Retryable = retryable
        };

    /// <summary>Executes subscribe effective asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="sourceName">The source name value.</param>
    /// <param name="source">The source value.</param>
    /// <param name="physicalProfile">The physical profile value.</param>
    /// <param name="settings">The settings value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <param name="processingInput">Whether this subscription feeds a processor requiring bounded startup buffering.</param>
    /// <returns>The operation's result.</returns>
    public ValueTask<Stream> SubscribeEffectiveAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string sourceName,
        MediaProbeResult source,
        PhysicalTranscodeProfile physicalProfile,
        LineupSettings settings,
        CancellationToken cancellationToken,
        bool processingInput = false
    )
        => SubscribeEffectiveCoreAsync(descriptor, acquisitionFactory, sourceName, source, physicalProfile, cancellationToken, processingInput, null);

    /// <summary>Uses the reserved acquisition for a new processor, or subscribes at the live edge if it is unavailable.</summary>
    public ValueTask<Stream> SubscribeEffectiveFromStartupAsync(
        ResolvedStreamingCandidate candidate,
        MediaProbeResult source,
        StreamStartupInput startupInput,
        CancellationToken cancellationToken,
        bool processingInput
    )
        => SubscribeEffectiveCoreAsync(candidate.Acquisition, candidate.OpenAsync, candidate.DiagnosticUri.AbsoluteUri, source,
            candidate.PhysicalProfile, cancellationToken, processingInput, startupInput);

    /// <summary>Claims a raw startup subscription only when it already holds the required unread prefix.</summary>
    public static Stream? TryClaimRawStartupInput(StreamStartupInput startupInput, int minimumBytes) =>
        startupInput.TryTake(minimumBytes) is { } reserved ? new SessionOwnedStream(reserved) : null;

    private async ValueTask<Stream> SubscribeEffectiveCoreAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string sourceName,
        MediaProbeResult source,
        PhysicalTranscodeProfile physicalProfile,
        CancellationToken cancellationToken,
        bool processingInput,
        StreamStartupInput? startupInput
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SourceDeinterlacePlanner.ShouldNormalize(source, physicalProfile))
        {
            if (processingInput && startupInput is not null)
            {
                var reserved = TryClaimRawStartupInput(startupInput, minimumBytes: 0);
                _logger.LogDebug("Startup input for {SourceName}: reused probe-window input {Reused}", sourceName, reserved is not null);
                if (reserved is not null)
                {
                    return reserved;
                }
                await startupInput.DisposeAsync();
            }
            return await SubscribeAsync(descriptor, acquisitionFactory, cancellationToken, processingInput);
        }

        var stage = CreateStage(
            "source-normalization",
            SourceDeinterlacePlanner.CreateArguments(source, physicalProfile),
            sourceName,
            physicalProfile.HardwareEncoding,
            SourceDeinterlacePlanner.CreateArguments(source, physicalProfile with { HardwareEncoding = new() }),
            CreatePhysicalAc4CopyPlan(source, physicalProfile), source);
        var lease = processingInput || startupInput is not null
            ? await _graph.AcquirePipelineAsync(descriptor, acquisitionFactory, [stage with { StartupInput = startupInput }], TimeSpan.Zero, cancellationToken, processingInput)
            : await _graph.AcquireTransformAsync(descriptor, stage.Key, acquisitionFactory, stage.Transform, cancellationToken);
        return new SessionOwnedStream(lease);
    }

    /// <summary>Gets effective source.</summary>
    /// <param name="source">The source value.</param>
    /// <param name="physicalProfile">The physical profile value.</param>
    /// <returns>The operation's result.</returns>
    public MediaProbeResult GetEffectiveSource(MediaProbeResult source, PhysicalTranscodeProfile physicalProfile) =>
        SourceDeinterlacePlanner.CreateEffectiveSource(source, physicalProfile);

    /// <summary>Executes subscribe mpeg ts asynchronously.</summary>
    /// <param name="descriptor">The descriptor value.</param>
    /// <param name="acquisitionFactory">The acquisition factory value.</param>
    /// <param name="sourceName">The source name value.</param>
    /// <param name="source">The source value.</param>
    /// <param name="physicalProfile">The physical profile value.</param>
    /// <param name="virtualProfile">The virtual profile value.</param>
    /// <param name="settings">The settings value.</param>
    /// <param name="keepWarmPeriod">The keep warm period value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public ValueTask<Stream> SubscribeMpegTsAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string sourceName,
        MediaProbeResult source,
        PhysicalTranscodeProfile physicalProfile,
        VirtualTranscodeProfile virtualProfile,
        LineupSettings settings,
        TimeSpan keepWarmPeriod,
        CancellationToken cancellationToken
    )
        => SubscribeMpegTsCoreAsync(descriptor, acquisitionFactory, sourceName, source, physicalProfile, virtualProfile, keepWarmPeriod, cancellationToken, null);

    /// <summary>Opens virtual MPEG-TS with optional reserved input and low-latency discovery and keyframes for relay output.</summary>
    public ValueTask<Stream> SubscribeVirtualMpegTsAsync(
        ResolvedStreamingCandidate candidate, MediaProbeResult source, VirtualTranscodeProfile virtualProfile,
        TimeSpan keepWarmPeriod, StreamStartupInput? startupInput, CancellationToken cancellationToken, bool preferLowLatencyStartup
    )
        => SubscribeMpegTsCoreAsync(candidate.Acquisition, candidate.OpenAsync, candidate.DiagnosticUri.AbsoluteUri, source, candidate.PhysicalProfile,
            virtualProfile, keepWarmPeriod, cancellationToken, startupInput, preferLowLatencyStartup);

    private async ValueTask<Stream> SubscribeMpegTsCoreAsync(
        StreamAcquisitionDescriptor descriptor,
        StreamAcquisitionFactory acquisitionFactory,
        string sourceName,
        MediaProbeResult source,
        PhysicalTranscodeProfile physicalProfile,
        VirtualTranscodeProfile virtualProfile,
        TimeSpan keepWarmPeriod,
        CancellationToken cancellationToken,
        StreamStartupInput? startupInput,
        bool preferLowLatencyStartup = false
    )
    {
        var stages = new List<StreamTransformStage>();
        var effectiveSource = source;
        if (SourceDeinterlacePlanner.ShouldNormalize(source, physicalProfile))
        {
            var physicalArguments = SourceDeinterlacePlanner.CreateArguments(source, physicalProfile);
            stages.Add(CreateStage("source-normalization", physicalArguments, sourceName, physicalProfile.HardwareEncoding,
                SourceDeinterlacePlanner.CreateArguments(source, physicalProfile with { HardwareEncoding = new() }),
                CreatePhysicalAc4CopyPlan(source, physicalProfile), source));
            effectiveSource = SourceDeinterlacePlanner.CreateEffectiveSource(source, physicalProfile);
        }

        var audioStreams = effectiveSource.Tracks
            .Where(track => track.Type == MediaTrackType.Audio)
            .Select(track => new AudioStreamInfo(track.Index, track.Codec, track.Channels ?? 0))
            .ToArray();
        var subtitles = effectiveSource.Tracks.Where(track => track.Type == MediaTrackType.Subtitle).ToArray();
        var sourceVideo = effectiveSource.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video);
        var videoStreamCount = effectiveSource.Tracks.Count(track => track.Type == MediaTrackType.Video);
        var virtualArguments = MpegTsTranscodePlanner.CreateFfmpegArguments(
            new Uri("http://lineup.invalid/source"),
            sourceVideo?.Codec,
            audioStreams,
            virtualProfile,
            subtitles,
            sourceVideo?.ScanType == VideoScanType.Interlaced,
            sourceVideo?.FrameRate,
            videoStreamCount,
            preferShortKeyframeInterval: preferLowLatencyStartup).ToList();
        virtualArguments[virtualArguments.IndexOf("http://lineup.invalid/source")] = "pipe:0";
        var softwareArguments = MpegTsTranscodePlanner.CreateFfmpegArguments(
            new Uri("http://lineup.invalid/source"), sourceVideo?.Codec, audioStreams, virtualProfile with { HardwareEncoding = new() },
            subtitles, sourceVideo?.ScanType == VideoScanType.Interlaced, sourceVideo?.FrameRate, videoStreamCount, preferShortKeyframeInterval: preferLowLatencyStartup).ToList();
        softwareArguments[softwareArguments.IndexOf("http://lineup.invalid/source")] = "pipe:0";
        var ac4CopyPlan = MpegTsAc4CopyPlan.Create(audioStreams.Select(track => track.CodecName), virtualProfile.Ac4Audio, videoStreamCount);
        var output = CreateStage("virtual-mpegts", virtualArguments, sourceName, virtualProfile.HardwareEncoding, softwareArguments, ac4CopyPlan, effectiveSource);
        var hevc = source.Tracks.Any(track => track is { Type: MediaTrackType.Video, Codec: "hevc" });
        if (preferLowLatencyStartup && startupInput is not null && stages.Count == 0 && virtualArguments.SequenceEqual(softwareArguments) &&
            MpegTsTranscodePlanner.CreateBoundedDiscoveryPlan(virtualArguments, effectiveSource) is { } startup)
        {
            output = output with
            {
                StartupTransform = new FfmpegGraphTransform(new FfmpegStreamTransform(
                    startup.Arguments, _processFactory, _logger, sourceName, ac4CopyPlan: ac4CopyPlan, timeProvider: _timeProvider, source: effectiveSource),
                    "output", startup.PacketIds.Count),
                StartupAlignment = new(HevcMpegTsStartup.MaximumPrefixBytes, prefix =>
                {
                    if (hevc)
                    {
                        var join = sourceVideo?.TransportStreamId is { } videoPid ? HevcMpegTsStartup.FindOffset(prefix, videoPid) : null;
                        if (join is not { } offset || MpegTsProgramTables.FindMatchingProgramOffset(prefix[offset..], startup.PacketIds) != 0)
                        {
                            _logger.LogDebug("Link sender could not verify an HEVC join with the expected program tracks for {SourceName}.", sourceName);
                            return null;
                        }
                        return offset;
                    }
                    var programOffset = MpegTsProgramTables.FindMatchingProgramOffset(prefix, startup.PacketIds);
                    if (programOffset is null)
                    {
                        _logger.LogDebug("Link sender could not verify the expected program tracks for {SourceName}.", sourceName);
                    }
                    return programOffset;
                })
            };
        }
        else if (preferLowLatencyStartup && hevc)
        {
            startupInput = null;
        }
        stages.Add(output);
        if (startupInput is not null)
        {
            stages[0] = stages[0] with { StartupInput = startupInput };
        }

        var lease = await _graph.AcquirePipelineAsync(descriptor, acquisitionFactory, stages, keepWarmPeriod, cancellationToken);
        return new SessionOwnedStream(lease);
    }

    /// <summary>Stops the tuner stream multiplexer asynchronously.</summary>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task that completes when the operation has finished.</returns>
    public Task StopAsync(CancellationToken cancellationToken) => _graph.StopAsync(cancellationToken);

    private static MpegTsAc4CopyPlan CreatePhysicalAc4CopyPlan(MediaProbeResult source, PhysicalTranscodeProfile profile) =>
        MpegTsAc4CopyPlan.Create(source.Tracks.Where(track => track.Type == MediaTrackType.Audio).Select(track => track.Codec),
            profile.Ac4Audio, source.Tracks.Any(track => track.Type == MediaTrackType.Video) ? 1 : 0);

    private StreamTransformStage CreateStage(
        string stage,
        IReadOnlyList<string> arguments,
        string sourceName,
        HardwareEncodingSettings hardware,
        IReadOnlyList<string> softwareArguments,
        MpegTsAc4CopyPlan ac4CopyPlan,
        MediaProbeResult source
    )
    {
        var effectiveHardware = hardware.Encoder != HardwareVideoEncoder.Software && arguments.Contains(HardwareVideoEncodingPlanner.GetEncoderName(hardware.Encoder)) ? hardware : null;
        var settingsKey = JsonSerializer.Serialize(new { Arguments = arguments, Hardware = effectiveHardware, Ac4PacketIds = ac4CopyPlan.PacketIds });
        return new StreamTransformStage(
            new StreamTransformKey(stage, settingsKey),
            new FfmpegGraphTransform(new FfmpegStreamTransform(arguments, _processFactory, _logger, sourceName, hardware, softwareArguments, ac4CopyPlan, source: source),
                stage == "source-normalization" ? "source" : "output"));
    }

    private sealed class SessionOwnedStream(IStreamSessionLease lease) : Stream, IStreamProducerCorrelation
    {
        private IStreamSessionLease? _lease = lease;

        private Stream Inner => _lease?.Stream ?? throw new ObjectDisposedException(nameof(SessionOwnedStream));

        /// <summary>Gets the producer node ID.</summary>
        public string ProducerNodeId => _lease?.ProducerNodeId ?? throw new ObjectDisposedException(nameof(SessionOwnedStream));

        /// <inheritdoc />
        public override bool CanRead => _lease?.Stream.CanRead == true;
        /// <inheritdoc />
        public override bool CanSeek => false;
        /// <inheritdoc />
        public override bool CanWrite => false;
        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
        /// <inheritdoc />
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Inner.ReadAsync(buffer, cancellationToken);

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _lease, null)?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }

        /// <inheritdoc />
        public override async ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _lease, null);
            if (owner is not null)
            {
                await owner.DisposeAsync();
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

    private sealed class LoggerAdapter<T>(ILogger logger) : ILogger<T>
    {
        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => logger.BeginScope(state);

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => logger.IsEnabled(logLevel);

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logger.Log(logLevel, eventId, state, exception, formatter);
    }
}
