using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>
/// Uses Jellyfin FFprobe to inspect a caller-owned media stream without application orchestration.
/// </summary>
public sealed class MediaStreamProbe
{
    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(20);
    private readonly ILogger _logger;
    private readonly IMediaProcessFactory _processFactory;

    /// <summary>Initializes a stream-level probe with its diagnostics and process factory.</summary>
    public MediaStreamProbe(ILogger logger, IMediaProcessFactory processFactory)
    {
        _logger = logger;
        _processFactory = processFactory;
    }

    /// <summary>Probes a readable stream without taking ownership of it.</summary>
    public async Task<MediaProbeResult> ProbeAsync(string sourceName, Stream input, CancellationToken cancellationToken)
    {
        using var operation = Lineup.Core.Extensibility.Diagnostics.LineupTelemetry.Begin("ffprobe", cancellationToken: cancellationToken);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(_probeTimeout);
        var probeToken = timeoutSource.Token;
        using var process = StartProcess(new MediaProcessRequest
        {
            FileName = "ffprobe",
            Arguments = MediaProbeParser.CreatePipeArguments(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        var inputTask = MediaStreamPump.PumpAsync(input, process, _logger, sourceName, probeToken);
        Task<string>? outputTask = null;
        Task<string>? errorTask = null;
        try
        {
            outputTask = process.StandardOutput.ReadToEndAsync(probeToken);
            errorTask = process.StandardError.ReadToEndAsync(probeToken);
            await process.WaitForExitAsync(probeToken);

            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
            {
                throw new MpegTsTranscodeException($"FFprobe exited with code {process.ExitCode}: {error.Trim()}");
            }

            var result = MediaProbeParser.Parse(output);
            _logger.LogDebug("FFprobe found {TrackCount} media track(s) for {InputSource}", result.Tracks.Count, sourceName);
            operation.Succeed();
            return result;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MpegTsTranscodeException($"FFprobe timed out after {_probeTimeout.TotalSeconds:0} seconds for {sourceName}.", ex);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            await MediaProcessAdmission.WaitForReleaseAsync(process);

            await ObserveTaskAsync(outputTask);
            await ObserveTaskAsync(errorTask);
            await ObserveTaskAsync(inputTask);
        }
    }

    private static async Task ObserveTaskAsync(Task<string>? task)
    {
        if (task is null || task.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task ObserveTaskAsync(Task task)
    {
        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    private Process StartProcess(MediaProcessRequest request)
    {
        try
        {
            return _processFactory.Start(request);
        }
        catch (MediaProcessException ex)
        {
            throw new MpegTsTranscodeException(ex.Message, ex);
        }
    }
}

/// <summary>Evaluates probe completeness from normalized source hints and merges richer observations.</summary>
public static class MediaProbeResultPolicy
{
    /// <summary>Gets whether the normalized source explicitly declares that it contains no audio.</summary>
    public static bool IsDeclaredVideoOnly(IReadOnlyDictionary<string, string> sourceMetadata) =>
        sourceMetadata.TryGetValue("audioCodec", out var audioCodec) && string.Equals(audioCodec?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>Annotates probe completeness without treating missing source hints as proof of a video-only source.</summary>
    public static MediaProbeResult Assess(MediaProbeResult result, IReadOnlyDictionary<string, string> sourceMetadata) =>
        result with
        {
            AudioDiscovery = HasAudio(result)
                ? AudioDiscoveryStatus.Detected
                : ExpectsAudio(sourceMetadata)
                    ? AudioDiscoveryStatus.ExpectedMissing
                    : IsDeclaredVideoOnly(sourceMetadata)
                        ? AudioDiscoveryStatus.DeclaredAbsent
                        : AudioDiscoveryStatus.Unknown
        };

    /// <summary>Gets whether normalized source metadata advertises an audio stream.</summary>
    public static bool ExpectsAudio(IReadOnlyDictionary<string, string> sourceMetadata)
    {
        ArgumentNullException.ThrowIfNull(sourceMetadata);
        if (!sourceMetadata.TryGetValue("audioCodec", out var audioCodec) || string.IsNullOrWhiteSpace(audioCodec))
        {
            return false;
        }
        var normalized = audioCodec.Trim();
        return !normalized.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Gets whether a probe result contains at least one audio track.</summary>
    public static bool HasAudio(MediaProbeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Tracks.Any(track => track.Type == MediaTrackType.Audio);
    }

    /// <summary>Merges two observations while retaining tracks omitted from the later probe.</summary>
    public static MediaProbeResult Merge(MediaProbeResult prior, MediaProbeResult refreshed)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(refreshed);
        var tracks = prior.Tracks.ToDictionary(track => (track.Index, track.Type));
        foreach (var track in refreshed.Tracks)
        {
            tracks.TryGetValue((track.Index, track.Type), out var previous);
            tracks[(track.Index, track.Type)] = track with { FrameRate = track.FrameRate ?? previous?.FrameRate };
        }
        return new MediaProbeResult(
            tracks.Values.OrderBy(track => track.Index).ThenBy(track => track.Type).ToArray(),
            refreshed.BitRate ?? prior.BitRate)
        {
            AudioDiscovery = tracks.Values.Any(track => track.Type == MediaTrackType.Audio) ? AudioDiscoveryStatus.Detected : prior.AudioDiscovery
        };
    }
}

/// <summary>
/// Builds FFprobe arguments and parses its JSON output.
/// </summary>
public static class MediaProbeParser
{
    private const string ShowEntries = "stream=index,id,codec_type,codec_name,profile,level,bit_rate,width,height,field_order,avg_frame_rate,r_frame_rate,channels,sample_rate,closed_captions:" +
        "stream_tags=language,title:" +
        "stream_disposition=default,forced,hearing_impaired:frame=media_type,stream_index,interlaced_frame:frame_side_data=side_data_type:format=bit_rate,format_name";
    private static readonly string[] _commonArguments =
    [
        "-v", "error",
        "-analyzeduration", "1000000"
    ];

    /// <summary>
    /// Creates deterministic FFprobe arguments for live media metadata.
    /// </summary>
    /// <param name="inputUri">The live media source.</param>
    /// <returns>The FFprobe argument list.</returns>
    public static IReadOnlyList<string> CreateArguments(Uri inputUri) =>
    [
        .. _commonArguments,
        "-probesize", "1000000",
        "-rw_timeout", "10000000",
        "-reconnect", "1",
        "-reconnect_streamed", "1",
        "-reconnect_on_http_error", "503",
        "-reconnect_delay_max", "2",
        "-reconnect_max_retries", "3",
        "-read_intervals", "%+3",
        "-show_frames",
        "-show_entries", ShowEntries,
        "-of", "json",
        inputUri.AbsoluteUri
    ];

    /// <summary>
    /// Creates deterministic FFprobe arguments for shared standard-input media.
    /// </summary>
    /// <returns>The FFprobe argument list.</returns>
    public static IReadOnlyList<string> CreatePipeArguments() =>
    [
        .. _commonArguments,
        "-probesize", "1000000",
        "-read_intervals", "%+3",
        "-show_frames",
        "-show_entries", ShowEntries,
        "-of", "json",
        "pipe:0"
    ];

    /// <summary>
    /// Parses FFprobe JSON output into typed media metadata.
    /// </summary>
    /// <param name="json">The FFprobe JSON payload.</param>
    /// <returns>The parsed media metadata.</returns>
    public static MediaProbeResult Parse(string json)
    {
        try
        {
            var result = JsonSerializer.Deserialize<FfprobeResult>(json) ?? new FfprobeResult();
            var hasEmbeddedClosedCaptions = result.Frames.Any(frame =>
                string.Equals(frame.MediaType, "video", StringComparison.OrdinalIgnoreCase) &&
                frame.SideDataList.Any(sideData => string.Equals(sideData.SideDataType, "ATSC A53 Part 4 Closed Captions", StringComparison.OrdinalIgnoreCase)));
            var interlacedVideoStreams = result.Frames
                .Where(frame =>
                    string.Equals(frame.MediaType, "video", StringComparison.OrdinalIgnoreCase) &&
                    frame.StreamIndex.HasValue &&
                    frame.InterlacedFrame == 1)
                .Select(frame => frame.StreamIndex!.Value)
                .ToHashSet();
            var isMpegTs = result.Format?.Name == "mpegts";
            var tracks = result.Streams
                .Select(stream => ParseTrack(stream, hasEmbeddedClosedCaptions, interlacedVideoStreams.Contains(stream.Index), isMpegTs))
                .Where(track => track is not null)
                .Cast<MediaTrackMetadata>()
                .ToList();
            if (hasEmbeddedClosedCaptions &&
                !tracks.Any(track => track.Type == MediaTrackType.Subtitle && track.Codec is "eia_608" or "eia_708"))
            {
                int index = tracks.Count == 0 ? 0 : tracks.Max(track => track.Index) + 1;
                tracks.Add(new MediaTrackMetadata(index, MediaTrackType.Subtitle, "eia_608", null, null, null, null, null)
                {
                    Title = "Closed Captions",
                    IsEmbeddedClosedCaptions = true,
                    SubtitlePresentation = SubtitlePresentation.WebVtt
                });
            }
            return new MediaProbeResult(tracks, ParseLong(result.Format?.BitRate));
        }
        catch (JsonException ex)
        {
            throw new MpegTsTranscodeException("FFprobe returned invalid stream metadata.", ex);
        }
    }

    private static MediaTrackMetadata? ParseTrack(FfprobeStream stream, bool hasEmbeddedClosedCaptions, bool hasInterlacedVideoFrames, bool isMpegTs)
    {
        var type = stream.CodecType switch
        {
            "video" => MediaTrackType.Video,
            "audio" => MediaTrackType.Audio,
            "subtitle" => MediaTrackType.Subtitle,
            _ => (MediaTrackType?)null
        };

        return type is null
            ? null
            : new MediaTrackMetadata(stream.Index, type.Value, stream.CodecName ?? "unknown", ParseLong(stream.BitRate), stream.Width, stream.Height, NormalizeChannelCount(stream.Channels), ParseInt(stream.SampleRate))
            {
                TransportStreamId = isMpegTs ? ParseTransportStreamId(stream.Id) : null,
                Profile = NormalizeMetadata(stream.Profile),
                Level = stream.Level,
                Language = NormalizeMetadata(stream.Tags?.Language),
                Title = NormalizeMetadata(stream.Tags?.Title),
                IsDefault = stream.Disposition?.Default == 1,
                IsForced = stream.Disposition?.Forced == 1,
                IsHearingImpaired = stream.Disposition?.HearingImpaired == 1,
                HasClosedCaptions = type == MediaTrackType.Video && (stream.ClosedCaptions > 0 || hasEmbeddedClosedCaptions),
                FrameRate = type == MediaTrackType.Video ? ParseFrameRate(stream.AverageFrameRate) ?? ParseFrameRate(stream.ReportedFrameRate) : null,
                ScanType = type == MediaTrackType.Video
                    ? hasInterlacedVideoFrames ? VideoScanType.Interlaced : ParseVideoScanType(stream.FieldOrder)
                    : VideoScanType.Unknown,
                SubtitlePresentation = type == MediaTrackType.Subtitle
                    ? SubtitleCapabilityPolicy.Classify(stream.CodecName)
                    : SubtitlePresentation.Unsupported
            };
    }

    private static int? ParseTransportStreamId(string? value) =>
        value is not null && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var id) &&
        id is > 0 and < 0x1fff ? id : null;

    private static long? ParseLong(string? value)
    {
        return long.TryParse(value, out var parsed) && parsed > 0 ? parsed : null;
    }

    private static MediaFrameRate? ParseFrameRate(string? value)
    {
        var parts = value?.Split('/');
        return parts is { Length: 2 } &&
            int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var numerator) && numerator > 0 &&
            int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var denominator) && denominator > 0
            ? new(numerator, denominator)
            : null;
    }

    private static int? ParseInt(string? value)
    {
        return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : null;
    }

    private static int? NormalizeChannelCount(int? value) => value is >= 1 and <= 64 ? value : null;

    private static VideoScanType ParseVideoScanType(string? fieldOrder) =>
        fieldOrder?.Trim().ToLowerInvariant() switch
        {
            "progressive" => VideoScanType.Progressive,
            "tt" or "bb" or "tb" or "bt" => VideoScanType.Interlaced,
            _ => VideoScanType.Unknown
        };

    private static string? NormalizeMetadata(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class FfprobeResult
    {
        /// <summary>
        /// Gets or sets streams.
        /// </summary>
        [JsonPropertyName("streams")]
        public List<FfprobeStream> Streams { get; init; } = [];

        /// <summary>Gets the probed media frames used for side-data inspection.</summary>
        [JsonPropertyName("frames")]
        public List<FfprobeFrame> Frames { get; init; } = [];

        /// <summary>
        /// Gets or sets format.
        /// </summary>
        [JsonPropertyName("format")]
        public FfprobeFormat? Format { get; init; }
    }

    private sealed class FfprobeFrame
    {
        /// <summary>Gets the frame media type.</summary>
        [JsonPropertyName("media_type")]
        public string? MediaType { get; init; }

        /// <summary>Gets the source stream index that emitted this frame.</summary>
        [JsonPropertyName("stream_index")]
        public int? StreamIndex { get; init; }

        /// <summary>Gets whether FFprobe marked this frame as interlaced.</summary>
        [JsonPropertyName("interlaced_frame")]
        public int? InterlacedFrame { get; init; }

        /// <summary>Gets the frame side-data entries.</summary>
        [JsonPropertyName("side_data_list")]
        public List<FfprobeSideData> SideDataList { get; init; } = [];
    }

    private sealed class FfprobeSideData
    {
        /// <summary>Gets the side-data type.</summary>
        [JsonPropertyName("side_data_type")]
        public string? SideDataType { get; init; }
    }

    private sealed class FfprobeStream
    {
        /// <summary>Gets the transport-specific stream identifier.</summary>
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        /// <summary>
        /// Gets or sets index.
        /// </summary>
        [JsonPropertyName("index")]
        public int Index { get; init; }

        /// <summary>
        /// Gets or sets codec type.
        /// </summary>
        [JsonPropertyName("codec_type")]
        public string? CodecType { get; init; }

        /// <summary>
        /// Gets or sets codec name.
        /// </summary>
        [JsonPropertyName("codec_name")]
        public string? CodecName { get; init; }

        /// <summary>Gets the codec profile.</summary>
        [JsonPropertyName("profile")]
        public string? Profile { get; init; }

        /// <summary>Gets the codec level.</summary>
        [JsonPropertyName("level")]
        public int? Level { get; init; }

        /// <summary>
        /// Gets or sets bit rate.
        /// </summary>
        [JsonPropertyName("bit_rate")]
        public string? BitRate { get; init; }

        /// <summary>
        /// Gets or sets width.
        /// </summary>
        [JsonPropertyName("width")]
        public int? Width { get; init; }

        /// <summary>
        /// Gets or sets height.
        /// </summary>
        [JsonPropertyName("height")]
        public int? Height { get; init; }

        /// <summary>Gets the video field order.</summary>
        [JsonPropertyName("field_order")]
        public string? FieldOrder { get; init; }

        /// <summary>Gets the average video frame rate.</summary>
        [JsonPropertyName("avg_frame_rate")]
        public string? AverageFrameRate { get; init; }

        /// <summary>Gets the reported video frame rate.</summary>
        [JsonPropertyName("r_frame_rate")]
        public string? ReportedFrameRate { get; init; }

        /// <summary>
        /// Gets or sets channels.
        /// </summary>
        [JsonPropertyName("channels")]
        public int? Channels { get; init; }

        /// <summary>
        /// Gets or sets sample rate.
        /// </summary>
        [JsonPropertyName("sample_rate")]
        public string? SampleRate { get; init; }

        /// <summary>Gets whether the stream reports embedded closed captions.</summary>
        [JsonPropertyName("closed_captions")]
        public int ClosedCaptions { get; init; }

        /// <summary>Gets the stream metadata tags.</summary>
        [JsonPropertyName("tags")]
        public FfprobeTags? Tags { get; init; }

        /// <summary>Gets the stream disposition flags.</summary>
        [JsonPropertyName("disposition")]
        public FfprobeDisposition? Disposition { get; init; }
    }

    private sealed class FfprobeTags
    {
        /// <summary>Gets the stream language tag.</summary>
        [JsonPropertyName("language")]
        public string? Language { get; init; }

        /// <summary>Gets the stream title.</summary>
        [JsonPropertyName("title")]
        public string? Title { get; init; }
    }

    private sealed class FfprobeDisposition
    {
        /// <summary>Gets the default disposition flag.</summary>
        [JsonPropertyName("default")]
        public int Default { get; init; }

        /// <summary>Gets the forced disposition flag.</summary>
        [JsonPropertyName("forced")]
        public int Forced { get; init; }

        /// <summary>Gets the hearing-impaired disposition flag.</summary>
        [JsonPropertyName("hearing_impaired")]
        public int HearingImpaired { get; init; }
    }

    private sealed class FfprobeFormat
    {
        /// <summary>Gets the demuxer name.</summary>
        [JsonPropertyName("format_name")]
        public string? Name { get; init; }

        /// <summary>
        /// Gets or sets bit rate.
        /// </summary>
        [JsonPropertyName("bit_rate")]
        public string? BitRate { get; init; }
    }
}

/// <summary>
/// Parses input track metadata emitted by FFmpeg while opening a live source.
/// </summary>
public static partial class FfmpegInputMetadataParser
{
    /// <summary>
    /// Attempts to parse one FFmpeg input stream description.
    /// </summary>
    /// <param name="line">A line written by FFmpeg to standard error.</param>
    /// <param name="track">The parsed media track when successful.</param>
    /// <returns><see langword="true"/> when the line describes a supported input track.</returns>
    public static bool TryParseTrack(string line, out MediaTrackMetadata track)
    {
        var streamMatch = StreamPattern().Match(line);
        if (!streamMatch.Success)
        {
            track = null!;
            return false;
        }

        var type = streamMatch.Groups["type"].Value switch
        {
            "Video" => MediaTrackType.Video,
            "Audio" => MediaTrackType.Audio,
            _ => MediaTrackType.Subtitle
        };
        var details = streamMatch.Groups["details"].Value;
        var resolutionMatch = ResolutionPattern().Match(details);
        var sampleRateMatch = SampleRatePattern().Match(details);
        track = new MediaTrackMetadata(
            int.Parse(streamMatch.Groups["index"].Value),
            type,
            streamMatch.Groups["codec"].Value,
            null,
            ParseOptionalInt(resolutionMatch, "width"),
            ParseOptionalInt(resolutionMatch, "height"),
            type == MediaTrackType.Audio ? ParseChannels(details) : null,
            ParseOptionalInt(sampleRateMatch, "rate"))
        {
            SubtitlePresentation = type == MediaTrackType.Subtitle
                ? SubtitleCapabilityPolicy.Classify(streamMatch.Groups["codec"].Value)
                : SubtitlePresentation.Unsupported
        };
        return true;
    }

    private static int? ParseChannels(string details)
    {
        if (details.Contains("mono", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (details.Contains("stereo", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        var surroundMatch = SurroundPattern().Match(details);
        if (surroundMatch.Success)
        {
            var channels = int.Parse(surroundMatch.Groups["major"].Value) +
                int.Parse(surroundMatch.Groups["minor"].Value) +
                ParseOptionalInt(surroundMatch, "height").GetValueOrDefault();
            return NormalizeChannelCount(channels);
        }

        return NormalizeChannelCount(ParseOptionalInt(ChannelCountPattern().Match(details), "count"));
    }

    private static int? ParseOptionalInt(Match match, string groupName)
    {
        return match.Success && int.TryParse(match.Groups[groupName].Value, out var value) ? value : null;
    }

    private static int? NormalizeChannelCount(int? value) => value is >= 1 and <= 64 ? value : null;

    [GeneratedRegex(@"^\s*Stream #0:(?<index>\d+)(?:\[[^\]]+\])?(?:\([^)]+\))?: (?<type>Video|Audio|Subtitle): (?<codec>[^,\s]+)(?<details>.*)$")]
    private static partial Regex StreamPattern();

    [GeneratedRegex(@"(?<width>\d{2,5})x(?<height>\d{2,5})")]
    private static partial Regex ResolutionPattern();

    [GeneratedRegex(@"(?<rate>\d+) Hz")]
    private static partial Regex SampleRatePattern();

    [GeneratedRegex(@"(?:^|,\s*)(?<major>\d{1,2})\.(?<minor>\d{1,2})(?:\.(?<height>\d{1,2}))?(?:\([^,)]*\))?(?=,|$)")]
    private static partial Regex SurroundPattern();

    [GeneratedRegex(@"(?<!\d)(?<count>\d{1,2}) channels?(?!\d)")]
    private static partial Regex ChannelCountPattern();
}
