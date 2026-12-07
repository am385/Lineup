namespace Lineup.Core.Streaming.FFmpeg;

using Lineup.Core.Common.Streaming;

/// <summary>
/// Plans shared source normalization for optional video and independent audio policies.
/// </summary>
public static class SourceDeinterlacePlanner
{
    /// <summary>
    /// Returns whether one confirmed interlaced video track requires the configured filter.
    /// </summary>
    public static bool ShouldDeinterlace(MediaTrackMetadata? video, SourceDeinterlacePolicy mode) =>
        mode != SourceDeinterlacePolicy.Preserve &&
        video?.Type == MediaTrackType.Video &&
        video.ScanType == VideoScanType.Interlaced;

    /// <summary>
    /// Returns whether the source requires shared deinterlacing.
    /// </summary>
    public static bool ShouldNormalize(MediaProbeResult source, SourceDeinterlacePolicy mode) =>
        ShouldDeinterlace(source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video), mode);

    /// <summary>Returns whether the effective physical profile requires a shared source transform.</summary>
    public static bool ShouldNormalize(MediaProbeResult source, PhysicalTranscodeProfile profile)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profile);
        var video = source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video);
        return video is not null && profile.AlwaysTranscodeVideo
            || ShouldDeinterlace(video, profile.Deinterlace)
            || profile.ConvertHevcToH264 && string.Equals(video?.Codec, "hevc", StringComparison.OrdinalIgnoreCase)
            || source.Tracks.Any(track => track.Type == MediaTrackType.Audio && ResolveAudioCodec(track.Codec, profile) != "copy");
    }

    /// <summary>Returns metadata for a source normalized with an effective topology profile, including audio-only sources.</summary>
    public static MediaProbeResult CreateEffectiveSource(MediaProbeResult source, PhysicalTranscodeProfile profile)
    {
        if (!ShouldNormalize(source, profile))
        {
            return source;
        }

        var primaryVideo = source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video);
        var outputIndex = 0;
        var tracks = new List<MediaTrackMetadata>();
        if (primaryVideo is not null)
        {
            tracks.Add(ShouldTranscodeVideo(primaryVideo, profile)
                ? primaryVideo with
                {
                    Index = outputIndex++,
                    TransportStreamId = null,
                    Codec = "h264",
                    BitRate = profile.MaximumVideoBitRateMbps * 1_000_000L,
                    BitRateIsTarget = true,
                    Profile = "High",
                    Level = 42,
                    FrameRate = ShouldDeinterlace(primaryVideo, profile.Deinterlace) && profile.Deinterlace == SourceDeinterlacePolicy.SourceFieldRate
                        ? primaryVideo.FrameRate?.Double()
                        : primaryVideo.FrameRate,
                    ScanType = SourceDeinterlacePlanner.ShouldDeinterlace(primaryVideo, profile.Deinterlace)
                        ? VideoScanType.Progressive
                        : primaryVideo.ScanType
                }
                : primaryVideo with { Index = outputIndex++, TransportStreamId = null });
        }
        tracks.AddRange(source.Tracks
            .Where(track => track.Type == MediaTrackType.Audio)
            .Select(track =>
            {
                var codec = ResolveAudioCodec(track.Codec, profile);
                return codec == "copy"
                    ? track with { Index = outputIndex++, TransportStreamId = null }
                    : track with
                    {
                        Index = outputIndex++,
                        TransportStreamId = null,
                        Codec = codec,
                        BitRate = codec == "ac3" ? 448_000 : 640_000,
                        BitRateIsTarget = true,
                        Channels = track.Channels is > 6 ? 6 : track.Channels,
                        SampleRate = AudioResamplePlanner.GetOutputSampleRate(track.Codec, track.SampleRate)
                    };
            }));
        tracks.AddRange(source.Tracks
            .Where(track => track.Type == MediaTrackType.Subtitle && (track.IsEmbeddedClosedCaptions || SubtitleCapabilityPolicy.CanCopyToMpegTs(track.Codec)))
            .Select(track => track with { Index = outputIndex++, TransportStreamId = null }));
        return source with { Tracks = tracks, BitRate = null };
    }

    /// <summary>Returns metadata for the remuxed virtual MPEG-TS stream delivered to isolated output workers.</summary>
    public static MediaProbeResult CreateVirtualMpegTsSource(MediaProbeResult source, VirtualTranscodeProfile profile)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profile);
        var effective = CreateEffectiveSource(source, new PhysicalTranscodeProfile
        {
            AlwaysTranscodeVideo = profile.AlwaysTranscodeVideo,
            HardwareEncoding = profile.HardwareEncoding,
            ConvertHevcToH264 = profile.ConvertHevcToH264,
            Deinterlace = profile.Deinterlace,
            Audio = profile.Audio,
            Ac4Audio = profile.Ac4Audio,
            Ac4TimestampCompensation = profile.Ac4TimestampCompensation,
            VideoPreset = profile.VideoPreset,
            VideoQuality = profile.VideoQuality,
            MaximumVideoBitRateMbps = profile.MaximumVideoBitRateMbps
        });
        var outputIndex = 0;
        var tracks = effective.Tracks
            .Where(track =>
                track.Type is MediaTrackType.Video or MediaTrackType.Audio ||
                track.Type == MediaTrackType.Subtitle &&
                (track.IsEmbeddedClosedCaptions || SubtitleCapabilityPolicy.CanCopyToMpegTs(track.Codec)))
            .OrderBy(track => track.Type)
            .ThenBy(track => track.Index)
            .Select(track => track with { Index = outputIndex++, TransportStreamId = null })
            .ToArray();
        return effective with { Tracks = tracks };
    }

    /// <summary>Creates FFmpeg arguments using an effective topology physical profile.</summary>
    public static IReadOnlyList<string> CreateArguments(MediaProbeResult source, PhysicalTranscodeProfile profile)
    {
        if (!ShouldNormalize(source, profile))
        {
            throw new ArgumentException("Shared source normalization requires at least one enabled physical-stage transform.", nameof(source));
        }

        var video = source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video);
        var deinterlace = ShouldDeinterlace(video, profile.Deinterlace);
        var transcodeVideo = ShouldTranscodeVideo(video, profile);
        List<string> arguments =
        [
            "-hide_banner", "-loglevel", "warning",
            "-analyzeduration", "10000000", "-probesize", "10000000",
            "-scan_all_pmts", "0",
            "-fflags", "+genpts"
        ];
        if (deinterlace)
        {
            arguments.AddRange(["-copyts", "-start_at_zero"]);
        }
        arguments.AddRange([
            "-i", "pipe:0",
            "-map", "0:v:0?", "-map", "0:a?", "-map_metadata", "0",
            "-c", "copy"
        ]);
        foreach (var subtitle in source.Tracks.Where(track => track.Type == MediaTrackType.Subtitle && SubtitleCapabilityPolicy.CanCopyToMpegTs(track.Codec)))
        {
            arguments.AddRange(["-map", $"0:{subtitle.Index}"]);
        }

        if (transcodeVideo)
        {
            arguments.AddRange(
            [
                "-c:v:0", "libx264",
                "-preset:v:0", profile.VideoPreset.ToString().ToLowerInvariant(),
                .. SoftwareVideoEncodingPlanner.CreateLowLatencyArguments(0, repeatHeaders: true),
                "-crf:v:0", profile.VideoQuality.ToString(),
                "-maxrate:v:0", $"{profile.MaximumVideoBitRateMbps}M",
                "-bufsize:v:0", $"{profile.MaximumVideoBitRateMbps * 2}M",
                "-profile:v:0", "high",
                "-level:v:0", "4.2",
                "-pix_fmt:v:0", "yuv420p",
                "-a53cc:v:0", "1",
                "-flags:v:0", "+cgop",
                "-g:v:0", "120",
                "-keyint_min:v:0", "60",
                "-sc_threshold:v:0", "0",
                "-force_key_frames:v:0", "expr:gte(t,n_forced*2)"
            ]);
            if (deinterlace)
            {
                arguments.AddRange([
                    "-filter:v:0", CreateFilter(profile.Deinterlace),
                    "-fps_mode:v:0", "passthrough"
                ]);
            }
        }

        var audioTracks = source.Tracks.Where(track => track.Type == MediaTrackType.Audio).ToArray();
        for (var index = 0; index < audioTracks.Length; index++)
        {
            var codec = ResolveAudioCodec(audioTracks[index].Codec, profile);
            if (codec == "copy")
            {
                continue;
            }

            arguments.AddRange([$"-c:a:{index}", codec, $"-b:a:{index}", codec == "ac3" ? "448k" : "640k"]);
            AudioResamplePlanner.AddArguments(arguments, audioTracks[index].Codec, index, profile.Ac4TimestampCompensation);
            if (audioTracks[index].Channels is > 6)
            {
                arguments.AddRange([$"-ac:a:{index}", "6"]);
            }
        }

        MpegTsAc4CopyPlan.Create(audioTracks.Select(track => track.Codec), profile.Ac4Audio, video is null ? 0 : 1).AddArguments(arguments);
        arguments.AddRange([
            "-f", "mpegts",
            "-mpegts_flags", "+resend_headers",
            "-flush_packets", "1",
            "-muxdelay", "0",
            "pipe:1"
        ]);
        var captionFrameRate = deinterlace && profile.Deinterlace == SourceDeinterlacePolicy.SourceFieldRate ? video?.FrameRate?.Double() : video?.FrameRate;
        return HardwareVideoEncodingPlanner.Apply(arguments, profile.HardwareEncoding,
            source.Tracks.Any(track => track.IsEmbeddedClosedCaptions) || video?.HasClosedCaptions == true, closedCaptionFrameRate: captionFrameRate);
    }

    /// <summary>
    /// Creates the FFmpeg deinterlacing filter for a configured mode.
    /// </summary>
    public static string CreateFilter(SourceDeinterlacePolicy mode) =>
        mode switch
        {
            SourceDeinterlacePolicy.SourceFrameRate => "bwdif=mode=send_frame:parity=auto:deint=interlaced",
            SourceDeinterlacePolicy.SourceFieldRate => "bwdif=mode=send_field:parity=auto:deint=interlaced",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Deinterlacing must be enabled to create a filter.")
        };

    private static bool ShouldTranscodeVideo(MediaTrackMetadata? video, PhysicalTranscodeProfile profile) =>
        video is not null && profile.AlwaysTranscodeVideo
        || ShouldDeinterlace(video, profile.Deinterlace)
        || profile.ConvertHevcToH264 && string.Equals(video?.Codec, "hevc", StringComparison.OrdinalIgnoreCase);

    private static string ResolveAudioCodec(string codec, PhysicalTranscodeProfile profile)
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
