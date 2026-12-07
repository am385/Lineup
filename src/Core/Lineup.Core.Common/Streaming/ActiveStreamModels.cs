namespace Lineup.Core.Common.Streaming;

/// <summary>
/// Identifies a hosted stream's output container.
/// </summary>
public enum HostedStreamFormat
{
    /// <summary>MPEG transport stream output.</summary>
    MpegTs = 0,

    /// <summary>Shared Common Media Application Format output.</summary>
    Cmaf = 2
}

/// <summary>Describes topology identities associated with one active hosted stream.</summary>
public sealed record ActiveStreamFlowContext
{
    /// <summary>Gets the selected physical device.</summary>
    public PhysicalDeviceId? PhysicalDeviceId { get; init; }

    /// <summary>Gets the selected provider channel.</summary>
    public SourceChannelId? SourceChannelId { get; init; }

    /// <summary>Gets the destination virtual device.</summary>
    public VirtualDeviceId? VirtualDeviceId { get; init; }

    /// <summary>Gets the optional generated source description.</summary>
    public string? SyntheticSource { get; init; }

    /// <summary>Gets the optional upstream producer graph node.</summary>
    public string? ProducerNodeId { get; init; }

    /// <summary>Gets the reusable output identity.</summary>
    public StreamSessionId? ReusableOutputId { get; init; }
}

/// <summary>
/// Describes how one source track is delivered to a client.
/// </summary>
public sealed record ActiveStreamTrack(
    MediaTrackType Type,
    string SourceCodec,
    string OutputCodec,
    long? SourceBitRate,
    long? OutputBitRate,
    int? SourceWidth,
    int? SourceHeight,
    int? SourceChannels,
    int? OutputChannels,
    int? OutputSampleRate
)
{
    /// <summary>Gets the absolute source stream index.</summary>
    public int SourceIndex { get; init; }

    /// <summary>Gets the source language tag.</summary>
    public string? Language { get; init; }

    /// <summary>Gets the source title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the output rendition title when one source track produces multiple outputs.</summary>
    public string? OutputTitle { get; init; }

    /// <summary>Gets whether the source marks this track as default.</summary>
    public bool IsDefault { get; init; }

    /// <summary>Gets whether the source marks this track as forced.</summary>
    public bool IsForced { get; init; }

    /// <summary>Gets whether the source marks this track for hearing-impaired viewers.</summary>
    public bool IsHearingImpaired { get; init; }

    /// <summary>Gets whether the source reports embedded closed captions.</summary>
    public bool HasClosedCaptions { get; init; }

    /// <summary>Gets whether this synthetic subtitle track represents captions embedded in a video stream.</summary>
    public bool IsEmbeddedClosedCaptions { get; init; }

    /// <summary>Gets whether this track is selected in the output.</summary>
    public bool IsSelected { get; init; } = true;

    /// <summary>Gets the subtitle presentation used for this output.</summary>
    public SubtitlePresentation? SubtitlePresentation { get; init; }

    /// <summary>Gets the packaged representation identifier used for measured output payload.</summary>
    public int? OutputBitRateStreamId { get; init; }
}

/// <summary>Describes one media track at a specific streaming stage.</summary>
public sealed record ActiveStreamMediaTrack(int Index, MediaTrackType Type, string Codec, long? BitRate, int? Width, int? Height, int? Channels, int? SampleRate)
{
    /// <summary>Gets the transport PID or packaged representation identifier for this stage.</summary>
    public int? BitRateStreamId { get; init; }

    /// <summary>Gets the measured elementary payload bitrate, independently of reported metadata.</summary>
    public long? MeasuredBitRate { get; init; }

    /// <summary>Gets whether the reported bitrate is a configured encoder target rather than observed input metadata.</summary>
    public bool BitRateIsTarget { get; init; }

    /// <summary>Gets the language tag.</summary>
    public string? Language { get; init; }

    /// <summary>Gets the track title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the rendition title.</summary>
    public string? RenditionTitle { get; init; }
}

/// <summary>Describes the complete media presented at one streaming stage.</summary>
public sealed record ActiveStreamMediaSnapshot(long? BitRate, IReadOnlyList<ActiveStreamMediaTrack> Tracks)
{
    /// <summary>Gets the measured container throughput for this exact producer stage.</summary>
    public StreamBitRateSnapshot? MeasuredRate { get; init; }

    /// <summary>Gets audio discovery completeness independently of decoded or audible playback evidence.</summary>
    public AudioDiscoveryStatus AudioDiscovery { get; init; }
}

/// <summary>Reports the video encoder selected by a running media producer, independently of its configured preference.</summary>
public sealed record VideoEncodingSnapshot(string Encoder, HardwareVideoEncoder? RequestedEncoder, bool SoftwareFallbackApplied)
{
    /// <summary>Gets effective CMAF video processing when supplied by its producer.</summary>
    public CmafVideoProcessingSnapshot? Processing { get; init; }
}

/// <summary>Describes effective CMAF filtering and QSV segment scheduling independently of saved settings.</summary>
public sealed record CmafVideoProcessingSnapshot(SourceDeinterlacePolicy Deinterlace, bool AutomaticDeinterlace, MediaFrameRate? FrameRate, int? GopFrames, bool UnknownGopRate);

/// <summary>Represents an active stream hosted by Lineup.</summary>
public sealed record ActiveStreamSnapshot(string SessionId, string Channel, HostedStreamFormat Format, DateTime StartedAtUtc, long? SourceBitRate, IReadOnlyList<ActiveStreamTrack> Tracks)
{
    /// <summary>Gets the effective processing performed by this output producer.</summary>
    public StreamProcessingSnapshot? Processing { get; init; }

    /// <summary>Gets resource identities of this viewer's reusable output producer, shared by all attached viewers.</summary>
    public IReadOnlyList<string> ResourceIds { get; init; } = [];

    /// <summary>Gets the requested video encoder when reported by the running media producer.</summary>
    public HardwareVideoEncoder? RequestedVideoEncoder { get; init; }

    /// <summary>Gets the selected FFmpeg video encoder or copy when reported by the running media producer.</summary>
    public string? ActiveVideoEncoder { get; init; }

    /// <summary>Gets whether an explicitly enabled pre-publication hardware-to-software fallback occurred.</summary>
    public bool HardwareFallbackApplied { get; init; }

    /// <summary>Gets the effective video processing selected for the CMAF output.</summary>
    public CmafVideoProcessingSnapshot? VideoProcessing { get; init; }

    /// <summary>Gets the originating trace identity, without credentials or network addresses.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the isolated worker's broker request identifier when applicable.</summary>
    public string? BrokerRequestId { get; init; }

    /// <summary>Gets the isolated worker's media-session identifier when applicable.</summary>
    public string? WorkerMediaSessionId { get; init; }

    /// <summary>Gets the isolated worker's latest startup stage when applicable.</summary>
    public string? WorkerStartupStage { get; init; }

    /// <summary>Gets the isolated worker's sanitized latest failure when applicable.</summary>
    public string? WorkerLastFailure { get; init; }

    /// <summary>Gets the remote network endpoint connected to the hosted stream.</summary>
    public string? ClientAddress { get; init; }

    /// <summary>Gets the optional client identifier used to notify an owning frontend.</summary>
    public string? ClientId { get; init; }

    /// <summary>Gets the stable authenticated external-client identifier.</summary>
    public string? AuthenticatedClientId { get; init; }

    /// <summary>Gets the safe authenticated external-client display name.</summary>
    public string? AuthenticatedClientName { get; init; }

    /// <summary>Gets topology identities associated with this stream.</summary>
    public ActiveStreamFlowContext? Flow { get; init; }

    /// <summary>Gets the raw media received from the physical source.</summary>
    public ActiveStreamMediaSnapshot? PhysicalInput { get; init; }

    /// <summary>Gets the effective media after physical-device processing.</summary>
    public ActiveStreamMediaSnapshot? PhysicalOutput { get; init; }

    /// <summary>Gets the final media delivered after virtual-device processing.</summary>
    public ActiveStreamMediaSnapshot? VirtualOutput { get; init; }
}
