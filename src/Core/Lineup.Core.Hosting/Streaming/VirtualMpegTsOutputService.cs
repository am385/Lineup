using System.Diagnostics;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Core.Hosting.Streaming;

/// <summary>Opens multiplexed MPEG-TS output for configured virtual devices.</summary>
public interface IVirtualMpegTsOutputService
{
    /// <summary>Opens one channel from a configured virtual device.</summary>
    Task<VirtualMpegTsOutput> OpenAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken);

    /// <summary>Opens one channel after physical transforms while retaining its effective virtual presentation profile.</summary>
    Task<VirtualMpegTsOutput> OpenPhysicalOutputAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken);
}

/// <summary>Owns one virtual MPEG-TS output stream and its effective metadata.</summary>
public sealed record VirtualMpegTsOutput(Stream Stream, MediaProbeResult RawSource, MediaProbeResult Source, VirtualTranscodeProfile Profile, ActiveStreamFlowContext Flow) : IAsyncDisposable
{
    /// <inheritdoc />
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

/// <summary>Uses the shared streaming graph for provider-neutral virtual MPEG-TS output.</summary>
public sealed class VirtualMpegTsOutputService : IVirtualMpegTsOutputService
{
    private readonly IStreamingRouteResolver _routes;
    private readonly ILineupSettingsService _settings;
    private readonly IMediaProbeService _probe;
    private readonly ITunerStreamMultiplexer _multiplexer;
    private readonly IChannelSlateStreamFactory _slates;
    private readonly ILogger<VirtualMpegTsOutputService> _logger;

    /// <summary>Initializes the virtual MPEG-TS output service.</summary>
    public VirtualMpegTsOutputService(
        IStreamingRouteResolver routes,
        ILineupSettingsService settings,
        IMediaProbeService probe,
        ITunerStreamMultiplexer multiplexer,
        IChannelSlateStreamFactory slates,
        ILogger<VirtualMpegTsOutputService> logger
    )
    {
        _routes = routes;
        _settings = settings;
        _probe = probe;
        _multiplexer = multiplexer;
        _slates = slates;
        _logger = logger;
    }

    /// <summary>Opens the virtual mpeg ts output service asynchronously.</summary>
    /// <param name="virtualDeviceId">The virtual device ID value.</param>
    /// <param name="channelNumber">The channel number value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async Task<VirtualMpegTsOutput> OpenAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken)
        => await OpenCoreAsync(virtualDeviceId, channelNumber, applyVirtualProfile: true, cancellationToken);

    /// <summary>Opens physical output asynchronously.</summary>
    /// <param name="virtualDeviceId">The virtual device ID value.</param>
    /// <param name="channelNumber">The channel number value.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async Task<VirtualMpegTsOutput> OpenPhysicalOutputAsync(VirtualDeviceId virtualDeviceId, string channelNumber, CancellationToken cancellationToken)
        => await OpenCoreAsync(virtualDeviceId, channelNumber, applyVirtualProfile: false, cancellationToken);

    private async Task<VirtualMpegTsOutput> OpenCoreAsync(VirtualDeviceId virtualDeviceId, string channelNumber, bool applyVirtualProfile, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelNumber);
        var started = Stopwatch.GetTimestamp();
        var route = await _routes.ResolveVirtualAsync(virtualDeviceId, channelNumber.Trim(), cancellationToken)
            ?? throw new KeyNotFoundException($"Channel '{channelNumber}' is not published by the requested virtual device.");
        var routeResolved = Stopwatch.GetTimestamp();
        var settings = _settings.Settings;
        var protection = ProtectedContentDetector.Detect(route);
        if (protection.IsProtected)
        {
            if (settings.ProtectedContentMode == ProtectedContentMode.ReturnError)
            {
                throw ProtectedContentDetector.CreateAcquisitionException(route);
            }
            return OpenProtectedSlate(route, channelNumber, cancellationToken);
        }
        ResolvedTunerStream selected;
        try
        {
            selected = await _multiplexer.SubscribeFirstAvailableAsync(route, cancellationToken);
        }
        catch (StreamAcquisitionException exception) when (
            exception.Category == PhysicalStreamFailureCategory.ProtectedContent && settings.ProtectedContentMode == ProtectedContentMode.StreamSlate)
        {
            return OpenProtectedSlate(route, channelNumber, cancellationToken);
        }
        var sourceSelected = Stopwatch.GetTimestamp();
        await using var reservation = selected.Stream;
        using var drainCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var drain = reservation.CopyToAsync(Stream.Null, drainCancellation.Token);
        VirtualMpegTsOutput? openedOutput = null;
        try
        {
            var multiplexer = _multiplexer as TunerStreamMultiplexer;
            await using var startupInput = multiplexer is not null && applyVirtualProfile
                ? await multiplexer.ReserveStartupInputAsync(selected.Candidate, TimeSpan.FromSeconds(5), cancellationToken)
                : null;
            var source = await ProbeBestEffortAsync(selected.Candidate, cancellationToken);
            var sourceProbed = Stopwatch.GetTimestamp();
            if (_multiplexer is not IEffectiveTunerStreamMultiplexer effective)
            {
                throw new InvalidOperationException("The configured stream multiplexer cannot produce virtual MPEG-TS output.");
            }

            var physicalSource = effective.GetEffectiveSource(source, selected.Candidate.PhysicalProfile);
            var keepWarm = TimeSpan.FromSeconds(settings.Streaming.KeepWarmPeriodSeconds);
            var linkOutput = string.Equals(route.VirtualDevice.Adapter.Kind, "lineup-link", StringComparison.OrdinalIgnoreCase);
            Stream output;
            // HEVC replay is only attempted by the Link output's IDR-aligned startup path.
            var replay = linkOutput || !source.Tracks.Any(track => track is { Type: MediaTrackType.Video, Codec: "hevc" }) ? startupInput : null;
            if (applyVirtualProfile && multiplexer is not null && (replay is not null || linkOutput))
            {
                output = await multiplexer.SubscribeVirtualMpegTsAsync(selected.Candidate, source, route.VirtualProfile, keepWarm, replay, cancellationToken, linkOutput);
            }
            else if (applyVirtualProfile)
            {
                output = await effective.SubscribeMpegTsAsync(
                    selected.Candidate.Acquisition,
                    selected.Candidate.OpenAsync,
                    selected.Candidate.DiagnosticUri.AbsoluteUri,
                    source,
                    selected.Candidate.PhysicalProfile,
                    route.VirtualProfile,
                    settings,
                    keepWarm,
                    cancellationToken);
            }
            else
            {
                output = await effective.SubscribeEffectiveAsync(
                    selected.Candidate.Acquisition,
                    selected.Candidate.OpenAsync,
                    selected.Candidate.DiagnosticUri.AbsoluteUri,
                    source,
                    selected.Candidate.PhysicalProfile,
                    settings,
                    cancellationToken);
            }
            var producerNodeId = (output as IStreamProducerCorrelation)?.ProducerNodeId;
            openedOutput = new VirtualMpegTsOutput(
                output,
                source,
                applyVirtualProfile
                    ? SourceDeinterlacePlanner.CreateVirtualMpegTsSource(physicalSource, route.VirtualProfile)
                    : physicalSource,
                route.VirtualProfile,
                new ActiveStreamFlowContext
                {
                    PhysicalDeviceId = selected.Candidate.SourceChannelId.PhysicalDeviceId,
                    SourceChannelId = selected.Candidate.SourceChannelId,
                    VirtualDeviceId = route.VirtualDevice.Id,
                    ProducerNodeId = producerNodeId
                });
            _logger.LogDebug(
                "Subscribed virtual MPEG-TS channel {Channel} on {VirtualDevice} with producer {ProducerNode}; " +
                "route {RouteMs:F1} ms, source selection {SelectionMs:F1} ms, probe {ProbeMs:F1} ms, pipeline subscription {SubscriptionMs:F1} ms",
                channelNumber, virtualDeviceId, producerNodeId,
                Stopwatch.GetElapsedTime(started, routeResolved).TotalMilliseconds,
                Stopwatch.GetElapsedTime(routeResolved, sourceSelected).TotalMilliseconds,
                Stopwatch.GetElapsedTime(sourceSelected, sourceProbed).TotalMilliseconds,
                Stopwatch.GetElapsedTime(sourceProbed).TotalMilliseconds);
            return openedOutput;
        }
        finally
        {
            try
            {
                await drainCancellation.CancelAsync();
                try
                {
                    await drain;
                }
                catch (OperationCanceledException) when (drainCancellation.IsCancellationRequested)
                {
                }
            }
            catch
            {
                if (openedOutput is not null)
                {
                    await openedOutput.DisposeAsync();
                }
                throw;
            }
        }
    }

    private VirtualMpegTsOutput OpenProtectedSlate(ResolvedStreamingRoute route, string channelNumber, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var media = ChannelSlatePlanner.CreateMedia();
        return new VirtualMpegTsOutput(
            _slates.OpenMpegTs(channelNumber.Trim()),
            media,
            media,
            route.VirtualProfile,
            new ActiveStreamFlowContext
            {
                VirtualDeviceId = route.VirtualDevice.Id,
                SyntheticSource = "Protected content slate"
            });
    }

    private async Task<MediaProbeResult> ProbeBestEffortAsync(ResolvedStreamingCandidate candidate, CancellationToken cancellationToken)
    {
        try
        {
            return await _probe.ProbeAsync(
                candidate.Acquisition,
                candidate.OpenAsync,
                candidate.DiagnosticUri.AbsoluteUri,
                candidate.SourceMetadata,
                cancellationToken);
        }
        catch (MpegTsTranscodeException exception)
        {
            _logger.LogWarning(
                "Unable to probe media metadata for {InputUri}; streaming will continue with unknown source details: {ProbeError}",
                candidate.DiagnosticUri,
                exception.Message);
            return new MediaProbeResult([], null);
        }
    }
}
