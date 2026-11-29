namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>
/// Describes an audio stream discovered in an input media source.
/// </summary>
/// <param name="Index">The input stream index reported by FFprobe.</param>
/// <param name="CodecName">The FFmpeg codec name.</param>
/// <param name="Channels">The number of audio channels.</param>
public sealed record AudioStreamInfo(int Index, string CodecName, int Channels);

/// <summary>
/// Represents an FFprobe or FFmpeg failure while producing an MPEG-TS stream.
/// </summary>
public sealed class MpegTsTranscodeException : Exception
{
    /// <summary>
    /// Initializes the exception with an error message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public MpegTsTranscodeException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes the exception with an error message and underlying exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused the transcode failure.</param>
    public MpegTsTranscodeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Builds deterministic FFprobe and FFmpeg argument lists for MPEG-TS audio transcoding.
/// </summary>
public static class MpegTsTranscodePlanner
{
    /// <summary>Creates candidate maps and PIDs that must be validated against the input program before reduced discovery.</summary>
    public static (IReadOnlyList<string> Arguments, IReadOnlySet<int> PacketIds)? CreateBoundedDiscoveryPlan(IReadOnlyList<string> standardArguments, MediaProbeResult source)
    {
        var video = source.Tracks.Where(track => track.Type == MediaTrackType.Video).ToArray();
        var audio = source.Tracks.Where(track => track.Type == MediaTrackType.Audio).ToArray();
        var subtitles = source.Tracks.Where(track => track.Type == MediaTrackType.Subtitle && !track.IsEmbeddedClosedCaptions &&
            SubtitleCapabilityPolicy.CanCopyToMpegTs(track.Codec)).ToArray();
        if (video is not [{ Width: > 0, Height: > 0, FrameRate.IsUsable: true }] ||
            source.AudioDiscovery != (audio.Length > 0 ? AudioDiscoveryStatus.Detected : AudioDiscoveryStatus.DeclaredAbsent) ||
            audio.Any(track => track is not { Channels: > 0, SampleRate: > 0 }) ||
            source.Tracks.Any(track => string.IsNullOrWhiteSpace(track.Codec) || track.Codec == "unknown"))
        {
            return null;
        }

        var mapped = video.Concat(audio).Concat(subtitles).ToArray();
        var packetIds = new HashSet<int>();
        if (mapped.Any(track => track.TransportStreamId is not (>= 0x20 and < 0x1fff) || !packetIds.Add(track.TransportStreamId.Value)) ||
            mapped.Length >= 0xf00)
        {
            return null;
        }

        var arguments = new List<string>(standardArguments.Count);
        for (var index = 0; index < standardArguments.Count; index++)
        {
            var argument = standardArguments[index];
            switch (argument)
            {
                case "-probesize":
                    arguments.AddRange([argument, "1000000"]);
                    index++;
                    break;
                case "-map":
                    index++;
                    break;
                case "-map_metadata":
                    AddRequiredTrackMaps(arguments, video, "v");
                    AddRequiredTrackMaps(arguments, audio, "a");
                    AddRequiredTrackMaps(arguments, subtitles, "s");
                    arguments.Add(argument);
                    break;
                default:
                    arguments.Add(argument);
                    break;
            }
        }
        return (arguments, packetIds);
    }

    private static void AddRequiredTrackMaps(List<string> arguments, IEnumerable<MediaTrackMetadata> tracks, string type)
    {
        foreach (var track in tracks)
        {
            arguments.AddRange(["-map", $"0:{type}:i:0x{track.TransportStreamId:x}"]);
        }
    }

    /// <summary>
    /// Creates FFmpeg arguments that copy video and apply per-track audio codec decisions.
    /// </summary>
    /// <param name="inputUri">The live media source.</param>
    /// <param name="sourceVideoCodec">The detected source video codec.</param>
    /// <param name="audioStreams">Audio stream metadata in output mapping order.</param>
    /// <param name="profile">The immutable effective video and audio transcode profile.</param>
    /// <param name="subtitleStreams">Detected standalone subtitle streams.</param>
    /// <param name="sourceVideoIsInterlaced">Whether the effective source video is confirmed interlaced.</param>
    /// <param name="sourceVideoFrameRate">The effective source frame rate before any virtual deinterlacing.</param>
    /// <param name="sourceVideoStreamCount">The number of mapped video streams; defaults to one when a video codec is supplied, otherwise zero.</param>
    /// <param name="preferShortKeyframeInterval">Whether to make already-encoded output easier to segment on a remote consumer.</param>
    /// <returns>The FFmpeg argument list.</returns>
    public static IReadOnlyList<string> CreateFfmpegArguments(
        Uri inputUri,
        string? sourceVideoCodec,
        IReadOnlyList<AudioStreamInfo> audioStreams,
        VirtualTranscodeProfile profile,
        IReadOnlyList<MediaTrackMetadata>? subtitleStreams = null,
        bool sourceVideoIsInterlaced = false,
        MediaFrameRate? sourceVideoFrameRate = null,
        int? sourceVideoStreamCount = null,
        bool preferShortKeyframeInterval = false
    )
        => CreateFfmpegArgumentsCore(
            inputUri,
            sourceVideoCodec,
            audioStreams,
            profile,
            subtitleStreams,
            sourceVideoIsInterlaced,
            sourceVideoFrameRate,
            sourceVideoStreamCount ?? (sourceVideoCodec is null ? 0 : 1),
            preferShortKeyframeInterval,
            codec => ResolveAudioCodec(codec, profile));

    private static IReadOnlyList<string> CreateFfmpegArgumentsCore(
        Uri inputUri,
        string? sourceVideoCodec,
        IReadOnlyList<AudioStreamInfo> audioStreams,
        VirtualTranscodeProfile profile,
        IReadOnlyList<MediaTrackMetadata>? subtitleStreams,
        bool sourceVideoIsInterlaced,
        MediaFrameRate? sourceVideoFrameRate,
        int sourceVideoStreamCount,
        bool preferShortKeyframeInterval,
        Func<string, string> resolveAudioCodec
    )
    {
        List<string> arguments =
        [
            "-hide_banner",
            "-loglevel", "warning",
            "-analyzeduration", "10000000",
            "-probesize", "10000000",
            "-scan_all_pmts", "0",
            "-fflags", "+genpts",
            "-i", inputUri.AbsoluteUri,
            "-map", "0:v?",
            "-map", "0:a?",
            "-map_metadata", "0",
            "-c", "copy"
        ];

        foreach (var subtitle in subtitleStreams ?? [])
        {
            if (subtitle.Type != MediaTrackType.Subtitle)
            {
                throw new ArgumentException($"Stream index {subtitle.Index} is not a subtitle stream.", nameof(subtitleStreams));
            }

            if (SubtitleCapabilityPolicy.CanCopyToMpegTs(subtitle.Codec))
            {
                arguments.AddRange(["-map", $"0:{subtitle.Index}"]);
            }
        }

        var deinterlace = sourceVideoIsInterlaced && profile.Deinterlace != SourceDeinterlacePolicy.Preserve;
        if (deinterlace)
        {
            var inputIndex = arguments.IndexOf("-i");
            arguments.InsertRange(inputIndex, ["-copyts", "-start_at_zero"]);
        }
        if (profile.AlwaysTranscodeVideo || deinterlace || profile.ConvertHevcToH264 && string.Equals(sourceVideoCodec, "hevc", StringComparison.OrdinalIgnoreCase))
        {
            arguments.AddRange(
            [
                profile.AlwaysTranscodeVideo ? "-c:v" : "-c:v:0", "libx264",
                "-preset", profile.VideoPreset.ToString().ToLowerInvariant(),
                .. SoftwareVideoEncodingPlanner.CreateLowLatencyArguments(0, repeatHeaders: true),
                "-crf", profile.VideoQuality.ToString(),
                "-maxrate", $"{profile.MaximumVideoBitRateMbps}M",
                "-bufsize", $"{profile.MaximumVideoBitRateMbps * 2}M",
                "-profile:v:0", "high",
                "-level:v:0", "4.2",
                "-pix_fmt:v:0", "yuv420p",
                "-a53cc:v:0", "1",
                "-flags:v:0", "+cgop",
                "-g:v:0", "120",
                "-keyint_min:v:0", "60",
                "-sc_threshold:v:0", "0"
            ]);
            if (preferShortKeyframeInterval)
            {
                arguments.AddRange(["-force_key_frames:v:0", "expr:gte(t,n_forced*1)"]);
            }
            if (profile.AlwaysTranscodeVideo)
            {
                for (var videoIndex = 1; videoIndex < sourceVideoStreamCount; videoIndex++)
                {
                    arguments.AddRange(SoftwareVideoEncodingPlanner.CreateLowLatencyArguments(videoIndex));
                }
            }
            if (deinterlace)
            {
                arguments.AddRange([
                    "-filter:v:0", SourceDeinterlacePlanner.CreateFilter(profile.Deinterlace),
                    "-fps_mode:v:0", "passthrough"
                ]);
            }
        }

        for (var audioIndex = 0; audioIndex < audioStreams.Count; audioIndex++)
        {
            var stream = audioStreams[audioIndex];
            var codec = resolveAudioCodec(stream.CodecName);
            if (codec == "copy")
            {
                continue;
            }

            arguments.Add($"-c:a:{audioIndex}");
            arguments.Add(codec);
            arguments.Add($"-b:a:{audioIndex}");
            arguments.Add(codec == "ac3" ? "448k" : "640k");
            AudioResamplePlanner.AddArguments(arguments, stream.CodecName, audioIndex, profile.Ac4TimestampCompensation);

            if (stream.Channels > 6)
            {
                arguments.Add($"-ac:a:{audioIndex}");
                arguments.Add("6");
            }
        }

        MpegTsAc4CopyPlan.Create(audioStreams.Select(stream => stream.CodecName), profile.Ac4Audio, sourceVideoStreamCount).AddArguments(arguments);
        arguments.AddRange(["-max_muxing_queue_size", "1024", "-mpegts_flags", "+resend_headers", "-muxdelay", "0", "-f", "mpegts", "pipe:1"]);

        var captionFrameRate = deinterlace && profile.Deinterlace == SourceDeinterlacePolicy.SourceFieldRate ? sourceVideoFrameRate?.Double() : sourceVideoFrameRate;
        return HardwareVideoEncodingPlanner.Apply(arguments, profile.HardwareEncoding,
            subtitleStreams?.Any(track => track.IsEmbeddedClosedCaptions) == true, closedCaptionFrameRate: captionFrameRate);
    }

    private static string ResolveAudioCodec(string codec, VirtualTranscodeProfile profile)
    {
        var policy = string.Equals(codec, "ac4", StringComparison.OrdinalIgnoreCase) ? profile.Ac4Audio : profile.Audio;
        return policy switch
        {
            OutputAudioPolicy.Ac3 => "ac3",
            OutputAudioPolicy.Eac3 => "eac3",
            _ => "copy"
        };
    }
}
