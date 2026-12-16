using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Microsoft.Extensions.Logging;

namespace Lineup.Plugin.WebPlayer.FFmpeg;

/// <summary>
/// Builds the single FFmpeg DASH muxer presentation shared by DASH and HLS clients.
/// </summary>
public static class CmafStreamPlanner
{
    private const int SegmentDurationSeconds = 2;
    private const int ManifestWindowSegments = 10;
    private const int ExtraWindowSegments = 5;

    /// <summary>Gets the minimum idle lifetime covering the advertised fragment window and retained playback grace.</summary>
    public static TimeSpan MinimumInactivityTimeout => TimeSpan.FromSeconds(SegmentDurationSeconds * (ManifestWindowSegments + ExtraWindowSegments));

    /// <summary>Checks that a DASH publication is a complete MPD before exposing or rewriting its snapshot.</summary>
    public static bool IsDashManifestComplete(string manifest) => TryParseDashManifest(manifest, System.Xml.Linq.LoadOptions.None, out _);

    private static bool TryParseDashManifest(string manifest, System.Xml.Linq.LoadOptions options, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out System.Xml.Linq.XDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(manifest))
        {
            return false;
        }
        try
        {
            var parsed = System.Xml.Linq.XDocument.Parse(manifest, options);
            if (parsed.Root?.Name != System.Xml.Linq.XName.Get("MPD", "urn:mpeg:dash:schema:mpd:2011"))
            {
                return false;
            }
            document = parsed;
            return true;
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    private static readonly HashSet<string> _copyEligibleAudioCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "ac3", "eac3", "ac4"
    };
    private static readonly HashSet<string> _copyEligibleVideoCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "h264", "hevc"
    };

    /// <summary>Gets the DASH manifest filename.</summary>
    public const string DashManifestName = "manifest.mpd";

    /// <summary>Initial MPEG-TS discovery budget for a confirmed, buffered HEVC source.</summary>
    public const int ReducedInputProbeBytes = 512_000;

    /// <summary>Gets the HLS master-playlist filename emitted by the DASH muxer.</summary>
    public const string HlsManifestName = "master.m3u8";

    /// <summary>Returns whether the selected source audio codec can be copied into fragmented MP4.</summary>
    public static bool CanCopySourceAudio(string? codec) => codec is not null && _copyEligibleAudioCodecs.Contains(codec);

    /// <summary>Returns whether the selected source video codec can be copied into fragmented MP4.</summary>
    public static bool CanCopySourceVideo(string? codec) => codec is not null && _copyEligibleVideoCodecs.Contains(codec);

    /// <summary>Validates and applies request-scoped stream overrides over the measured compatibility profile.</summary>
    public static CmafStreamRequest ApplyOverrides(CmafStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var overrides = request.Overrides ?? throw new ArgumentException("Stream overrides are required.", nameof(request));
        ValidateOverrides(overrides);
        if (!overrides.Enabled)
        {
            return request;
        }

        var hasProfile = CmafCompatibilityProfilePolicy.IsValid(request.CompatibilityProfile);
        return request with
        {
            Quality = overrides.Quality ?? (hasProfile ? WebPlayerQuality.AppDefault : request.Quality),
            PreferredVideo = overrides.Video ?? (hasProfile ? CmafPreferredVideo.Auto : request.PreferredVideo),
            PreferredAudio = overrides.Audio ?? (hasProfile ? CmafPreferredAudio.Auto : request.PreferredAudio),
            FallbackAudio = overrides.FallbackAudio ?? request.FallbackAudio,
            CompatibilityProfile = CmafCompatibilityOverridePolicy.CreateEffectiveProfile(request.CompatibilityProfile, overrides)
        };
    }

    /// <summary>Applies HEVC video defaults to the effective source; audio defaults are resolved separately for each rendition.</summary>
    public static CmafStreamRequest ApplyTopologyProfile(CmafStreamRequest request, VirtualTranscodeProfile profile, MediaProbeResult source)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(source);
        if (!request.Overrides.Enabled || !request.Overrides.Video.HasValue)
        {
            if (profile.ConvertHevcToH264 && string.Equals(source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video)?.Codec, "hevc", StringComparison.OrdinalIgnoreCase))
            {
                request = request with { PreferredVideo = CmafPreferredVideo.Fallback };
            }
        }
        return request;
    }

    /// <summary>Applies the effective profile to video and one audio track, preserving explicit browser audio overrides.</summary>
    public static CmafStreamRequest ApplyTopologyProfile(CmafStreamRequest request, VirtualTranscodeProfile profile, MediaProbeResult source, MediaTrackMetadata? selectedAudio)
    {
        request = ApplyTopologyProfile(request, profile, source);
        if (!request.Overrides.Enabled || !request.Overrides.Audio.HasValue)
        {
            var audioPolicy = string.Equals(selectedAudio?.Codec, "ac4", StringComparison.OrdinalIgnoreCase)
                ? profile.Ac4Audio
                : profile.Audio;
            request = audioPolicy switch
            {
                OutputAudioPolicy.Ac3 => request with { PreferredAudio = CmafPreferredAudio.Fallback, FallbackAudio = CmafFallbackAudio.Ac3 },
                OutputAudioPolicy.Eac3 => request with { PreferredAudio = CmafPreferredAudio.Fallback, FallbackAudio = CmafFallbackAudio.Eac3 },
                _ => request
            };
        }
        return request;
    }

    /// <summary>Validates manual override values without accepting Auto as an explicit override.</summary>
    public static void ValidateOverrides(CmafStreamOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (!overrides.Enabled)
        {
            return;
        }
        if (overrides.Protocol is { } protocol && protocol is not (CmafPlaybackProtocol.Dash or CmafPlaybackProtocol.Hls))
        {
            throw new ArgumentException("A protocol override must select DASH or HLS.", nameof(overrides));
        }
        if (overrides.Quality is { } quality && !Enum.IsDefined(quality))
        {
            throw new ArgumentException("The quality override is invalid.", nameof(overrides));
        }
        if (overrides.Video is { } video && video is not (CmafPreferredVideo.Source or CmafPreferredVideo.Fallback))
        {
            throw new ArgumentException("A video override must select Source or H.264 fallback.", nameof(overrides));
        }
        if (overrides.Audio is { } audio && audio is not (CmafPreferredAudio.Source or CmafPreferredAudio.Fallback))
        {
            throw new ArgumentException("An audio override must select Source or fallback.", nameof(overrides));
        }
        if (overrides.FallbackAudio is { } fallback && !Enum.IsDefined(fallback))
        {
            throw new ArgumentException("The fallback-audio override is invalid.", nameof(overrides));
        }
    }

    /// <summary>Creates an RFC 6381 HEVC codec string from FFprobe profile and level metadata.</summary>
    public static string? CreateHevcCodecString(MediaTrackMetadata? video)
    {
        if (video is null || !string.Equals(video.Codec, "hevc", StringComparison.OrdinalIgnoreCase) || video.Level is not > 0)
        {
            return null;
        }

        var profile = video.Profile?.Trim() switch
        {
            "Main" => "1.6",
            "Main 10" => "2.4",
            "Main Still Picture" => "3",
            _ => null
        };
        return profile is null ? null : $"hvc1.{profile}.L{video.Level.Value}";
    }

    /// <summary>Supplies HEVC codec signaling omitted by FFmpeg's DASH muxer when source video is copied.</summary>
    public static string RewriteManifestCodecs(string manifest, string hevcCodec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(hevcCodec);
        return manifest
            .Replace("codecs=\"\"", $"codecs=\"{hevcCodec}\"", StringComparison.Ordinal)
            .Replace("CODECS=\",", $"CODECS=\"{hevcCodec},", StringComparison.Ordinal);
    }

    /// <summary>Validates and rewrites one DASH snapshot with a single request-scoped parse; returns false and the original snapshot when publication is incomplete.</summary>
    public static bool TryRewriteDashManifest(string manifest, IReadOnlyList<CmafAudioRendition> renditions, string? hevcCodec, out string rewritten)
    {
        ArgumentNullException.ThrowIfNull(renditions);
        rewritten = manifest;
        var options = renditions.Count == 0 ? System.Xml.Linq.LoadOptions.None : System.Xml.Linq.LoadOptions.PreserveWhitespace;
        if (!TryParseDashManifest(manifest, options, out var document))
        {
            return false;
        }
        if (renditions.Count > 0)
        {
            rewritten = RewriteManifestAudioLabels(document, renditions);
        }
        if (hevcCodec is not null)
        {
            rewritten = RewriteManifestCodecs(rewritten, hevcCodec);
        }
        return true;
    }

    /// <summary>Supplies user-facing audio labels omitted by FFmpeg's DASH and HLS manifest writers.</summary>
    public static string RewriteManifestAudioLabels(string manifest, IReadOnlyList<CmafAudioRendition> renditions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifest);
        ArgumentNullException.ThrowIfNull(renditions);
        if (renditions.Count == 0)
        {
            return manifest;
        }

        if (manifest.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            for (var index = 0; index < renditions.Count; index++)
            {
                var rendition = renditions[index];
                var marker = $"NAME=\"audio_{index + 1}\"";
                var replacement = $"NAME=\"{EscapeHlsAttribute(CreateAudioTitle(rendition.Source, rendition.Plan.MediaTitle))}\"";
                var language = rendition.Source.Language;
                if (!string.IsNullOrWhiteSpace(language))
                {
                    replacement += $",LANGUAGE=\"{EscapeHlsAttribute(language)}\"";
                }
                manifest = manifest.Replace(marker, replacement, StringComparison.Ordinal);
            }
            return manifest;
        }

        return RewriteManifestAudioLabels(System.Xml.Linq.XDocument.Parse(manifest, System.Xml.Linq.LoadOptions.PreserveWhitespace), renditions);
    }

    private static string RewriteManifestAudioLabels(System.Xml.Linq.XDocument document, IReadOnlyList<CmafAudioRendition> renditions)
    {
        var root = document.Root ?? throw new System.Xml.XmlException("The DASH manifest has no root element.");
        var audioSets = root
            .Descendants(root.Name.Namespace + "AdaptationSet")
            .Where(element => string.Equals((string?)element.Attribute("contentType"), "audio", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        for (var index = 0; index < Math.Min(audioSets.Length, renditions.Count); index++)
        {
            var rendition = renditions[index];
            audioSets[index].AddFirst(new System.Xml.Linq.XElement(root.Name.Namespace + "Label", CreateAudioTitle(rendition.Source, rendition.Plan.MediaTitle)));
        }
        return document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Rewrites HLS program dates from the shared DASH presentation timeline so separate audio and video playlists remain synchronized.
    /// </summary>
    public static string RewriteHlsProgramDateTimes(string playlist, string dashManifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlist);
        ArgumentException.ThrowIfNullOrWhiteSpace(dashManifest);
        return RewriteHlsProgramDateTimes(playlist, System.Xml.Linq.XDocument.Parse(dashManifest));
    }

    /// <summary>Validates a DASH snapshot once before rewriting HLS dates; returns false and the original playlist when DASH publication is incomplete.</summary>
    public static bool TryRewriteHlsProgramDateTimes(string playlist, string dashManifest, out string rewritten)
    {
        rewritten = playlist;
        if (!TryParseDashManifest(dashManifest, System.Xml.Linq.LoadOptions.None, out var document))
        {
            return false;
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(playlist);
        rewritten = RewriteHlsProgramDateTimes(playlist, document);
        return true;
    }

    /// <summary>Reads and rewrites a borrowed HLS playlist only after validating the DASH snapshot in a single parse.</summary>
    public static bool TryReadAndRewriteHlsProgramDateTimes(TextReader playlistReader, string dashManifest, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? rewritten)
    {
        ArgumentNullException.ThrowIfNull(playlistReader);
        rewritten = null;
        if (!TryParseDashManifest(dashManifest, System.Xml.Linq.LoadOptions.None, out var document))
        {
            return false;
        }
        var playlist = playlistReader.ReadToEnd();
        ArgumentException.ThrowIfNullOrWhiteSpace(playlist);
        rewritten = RewriteHlsProgramDateTimes(playlist, document);
        return true;
    }

    private static string RewriteHlsProgramDateTimes(string playlist, System.Xml.Linq.XDocument document)
    {
        var root = document.Root ?? throw new System.Xml.XmlException("The DASH manifest has no root element.");
        if (!DateTimeOffset.TryParse(
                (string?)root.Attribute("availabilityStartTime"),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var availabilityStart))
        {
            return playlist;
        }

        var lines = playlist.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var fragments = ParseHlsFragments(lines);
        if (fragments.Length == 0)
        {
            return playlist;
        }

        var representationIds = fragments.Select(fragment => fragment.RepresentationId).Distinct().ToArray();
        if (representationIds.Length != 1)
        {
            throw new InvalidOperationException("An HLS media playlist must reference one CMAF representation.");
        }

        var xmlNamespace = root.Name.Namespace;
        var representationId = representationIds[0].ToString(System.Globalization.CultureInfo.InvariantCulture);
        var representation = root
            .Descendants(xmlNamespace + "Representation")
            .SingleOrDefault(element => string.Equals((string?)element.Attribute("id"), representationId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"DASH representation {representationIds[0]} was not found.");
        var template = representation.Element(xmlNamespace + "SegmentTemplate")
            ?? representation.Parent?.Element(xmlNamespace + "SegmentTemplate")
            ?? throw new InvalidOperationException($"DASH representation {representationIds[0]} has no segment template.");
        var timeline = template.Element(xmlNamespace + "SegmentTimeline")
            ?? throw new InvalidOperationException($"DASH representation {representationIds[0]} has no segment timeline.");
        var timescale = ParseRequiredPositiveLong(template.Attribute("timescale"), "timescale");
        var startNumber = ParseRequiredNonNegativeLong(template.Attribute("startNumber"), "startNumber");
        var requestedNumbers = fragments.Select(fragment => fragment.SegmentNumber).ToHashSet();
        var segmentStarts = ExpandSegmentStarts(timeline, startNumber, requestedNumbers);
        var presentationStarts = new double?[fragments.Length];
        var anchorIndex = -1;
        for (var index = 0; index < fragments.Length; index++)
        {
            if (segmentStarts.TryGetValue(fragments[index].SegmentNumber, out var start))
            {
                presentationStarts[index] = (double)start / timescale;
                anchorIndex = index;
                break;
            }
        }
        if (anchorIndex < 0)
        {
            return playlist;
        }

        for (var index = anchorIndex - 1; index >= 0; index--)
        {
            presentationStarts[index] = presentationStarts[index + 1] - fragments[index].DurationSeconds;
        }
        for (var index = anchorIndex + 1; index < fragments.Length; index++)
        {
            presentationStarts[index] = presentationStarts[index - 1] + fragments[index - 1].DurationSeconds;
        }

        for (var index = 0; index < fragments.Length; index++)
        {
            var fragment = fragments[index];
            var programDateIndex = fragment.LineIndex - 1;
            if (programDateIndex < 0 || !lines[programDateIndex].StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal))
            {
                return playlist;
            }

            var presentationTicks = (long)Math.Round(
                presentationStarts[index]!.Value * TimeSpan.TicksPerSecond,
                MidpointRounding.AwayFromZero);
            var programDate = availabilityStart + TimeSpan.FromTicks(presentationTicks);
            programDate = new DateTimeOffset(
                (programDate.Ticks + (TimeSpan.TicksPerMillisecond / 2)) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond,
                TimeSpan.Zero);
            lines[programDateIndex] = $"#EXT-X-PROGRAM-DATE-TIME:{programDate:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}";
        }

        var newline = playlist.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return string.Join(newline, lines);
    }

    /// <summary>Validates selected CMAF tracks with the same selection and caption-extraction policy as Watch.</summary>
    public static WebPlayerTrackSelection SelectTracks(MediaProbeResult source, CmafStreamRequest request, bool extractEmbeddedCaptions = false)
    {
        return WebPlayerTrackPlanner.SelectTracks(source, request.AudioTrack, request.SubtitleTrack, request.SubtitlePresentation, request.EmbeddedCaptions, extractEmbeddedCaptions);
    }

    /// <summary>Resolves the configured fallback profile.</summary>
    public static CmafFallbackAudio ResolveFallbackAudio(CmafStreamRequest request)
    {
        if (request.FallbackAudio is { } fallback)
        {
            return Enum.IsDefined(fallback)
                ? fallback
                : throw new ArgumentOutOfRangeException(nameof(request), fallback, "Unsupported CMAF fallback audio.");
        }

        return CmafFallbackAudio.AacStereo;
    }

    /// <summary>Creates the effective audio plan, including source-copy fallback.</summary>
    public static CmafAudioPlan CreateAudioPlan(MediaTrackMetadata? audio, CmafPreferredAudio preferredAudio, CmafFallbackAudio fallback)
    {
        if (!Enum.IsDefined(preferredAudio))
        {
            throw new ArgumentOutOfRangeException(nameof(preferredAudio), preferredAudio, "Unsupported CMAF preferred audio.");
        }

        if (preferredAudio is CmafPreferredAudio.Source or CmafPreferredAudio.Auto && CanCopySourceAudio(audio?.Codec))
        {
            return new CmafAudioPlan(true, audio!.Codec, audio.Channels, audio.BitRate, audio.SampleRate, "Source");
        }

        var sourceChannels = audio?.Channels;
        var (codec, maximumChannels, bitRate, title) = fallback switch
        {
            CmafFallbackAudio.Eac3 => ("eac3", 6, 640_000, "Fallback EAC3"),
            CmafFallbackAudio.Ac3 => ("ac3", 6, 448_000, "Fallback AC3"),
            CmafFallbackAudio.AacUpTo7Point1 => ("aac", 8, 0, "Fallback AAC up to 7.1"),
            CmafFallbackAudio.AacUpTo5Point1 => ("aac", 6, 0, "Fallback AAC up to 5.1"),
            CmafFallbackAudio.AacStereo => ("aac", 2, 0, "Fallback AAC Stereo"),
            _ => throw new ArgumentOutOfRangeException(nameof(fallback), fallback, "Unsupported CMAF fallback audio.")
        };
        var channels = sourceChannels.HasValue ? Math.Min(sourceChannels.Value, maximumChannels) : 2;
        var effectiveBitRate = codec == "aac" ? Math.Max(channels, 2) * 64_000 : bitRate;
        return new CmafAudioPlan(false, codec, channels, effectiveBitRate, 48_000, title);
    }

    /// <summary>Creates one source-copy or configured fallback audio rendition without speculative duplicate encoding.</summary>
    public static IReadOnlyList<CmafAudioPlan> CreateAudioRenditions(MediaTrackMetadata? audio, CmafPreferredAudio preferredAudio, CmafFallbackAudio fallback)
    {
        return [CreateAudioPlan(audio, preferredAudio, fallback)];
    }

    /// <summary>Resolves topology audio policy independently for each track before applying browser compatibility and explicit overrides.</summary>
    public static IReadOnlyList<CmafAudioRendition> CreatePresentationAudioRenditions(MediaProbeResult source, MediaTrackMetadata? preferredAudio, CmafStreamRequest request, VirtualTranscodeProfile profile)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(request.Overrides);
        _ = ResolveFallbackAudio(request);
        var renditions = new List<CmafAudioRendition>();
        foreach (var audio in source.Tracks.Where(track => track.Type == MediaTrackType.Audio).OrderByDescending(track => track.Index == preferredAudio?.Index).ThenBy(track => track.Index))
        {
            var effective = ApplyTopologyProfile(request, profile, source, audio);
            var fallback = ResolveFallbackAudio(effective);
            if (!CmafCompatibilityProfilePolicy.IsUsable(effective.CompatibilityProfile) &&
                !(effective.Overrides.Enabled && (effective.Overrides.Audio.HasValue || effective.Overrides.FallbackAudio.HasValue)) &&
                effective.BrowserAudioSupport is { Aac: true } support)
            {
                var plan = CreateAudioPlan(audio, effective.PreferredAudio, fallback);
                var supported = plan.Codec.ToLowerInvariant() switch
                {
                    "ac3" => support.Ac3,
                    "eac3" => support.Eac3,
                    _ => null
                };
                if (supported == false)
                {
                    effective = effective with { PreferredAudio = CmafPreferredAudio.Fallback };
                    fallback = CmafFallbackAudio.AacStereo;
                }
            }
            renditions.AddRange(CreatePresentationAudioRenditions(
                source with { Tracks = [audio] },
                audio,
                effective.PreferredAudio,
                fallback,
                effective.CompatibilityProfile,
                effective.Overrides.Enabled ? effective.Overrides.FallbackAudio : null,
                effective.Overrides.Enabled && effective.Overrides.Audio.HasValue));
        }
        return renditions;
    }

    /// <summary>Creates one copy-first or compatibility rendition for every source audio track using an already-resolved audio policy.</summary>
    public static IReadOnlyList<CmafAudioRendition> CreatePresentationAudioRenditions(
        MediaProbeResult source,
        MediaTrackMetadata? preferredAudio,
        CmafPreferredAudio preferredAudioPolicy,
        CmafFallbackAudio fallback,
        CmafCompatibilityProfile? compatibilityProfile = null,
        CmafFallbackAudio? automaticFallbackOverride = null,
        bool manualPolicyOverride = false
    )
    {
        var audioTracks = source.Tracks
            .Where(track => track.Type == MediaTrackType.Audio)
            .OrderByDescending(track => track.Index == preferredAudio?.Index)
            .ThenBy(track => track.Index)
            .ToArray();
        var renditions = new List<CmafAudioRendition>();
        foreach (var audio in audioTracks)
        {
            if (preferredAudioPolicy == CmafPreferredAudio.Auto && CmafCompatibilityProfilePolicy.IsUsable(compatibilityProfile))
            {
                if (CmafCompatibilityProfilePolicy.SupportsAudio(compatibilityProfile!, audio) && CanCopySourceAudio(audio.Codec))
                {
                    var sourcePlan = CreateAudioPlan(audio, CmafPreferredAudio.Source, fallback);
                    renditions.Add(new CmafAudioRendition(audio, sourcePlan with { Title = CreateAudioTitle(audio, "Auto · Source (browser tested)") }));
                    continue;
                }

                var measuredFallback = automaticFallbackOverride ?? CmafCompatibilityProfilePolicy.SelectFallbackAudio(compatibilityProfile!, audio.Channels ?? 2);
                if (!measuredFallback.HasValue)
                {
                    throw new InvalidOperationException($"The browser compatibility profile has no playable audio output for source track {audio.Index}.");
                }
                var fallbackPlan = CreateAudioPlan(audio, CmafPreferredAudio.Fallback, measuredFallback.Value);
                var fallbackReason = automaticFallbackOverride.HasValue ? "manual fallback override" : "source unverified";
                renditions.Add(new CmafAudioRendition(audio, fallbackPlan with { Title = CreateAudioTitle(audio, $"Auto · {fallbackPlan.Title} ({fallbackReason})") }));
                continue;
            }

            var effectivePolicy = preferredAudioPolicy == CmafPreferredAudio.Auto ? CmafPreferredAudio.Source : preferredAudioPolicy;
            foreach (var plan in CreateAudioRenditions(audio, effectivePolicy, fallback))
            {
                var title = manualPolicyOverride ? $"Override · {plan.Title}" : plan.Title;
                renditions.Add(new CmafAudioRendition(audio, plan with { Title = CreateAudioTitle(audio, title) }));

                if (!manualPolicyOverride &&
                    CmafCompatibilityProfilePolicy.IsUsable(compatibilityProfile) &&
                    !CmafCompatibilityProfilePolicy.SupportsAudio(
                        compatibilityProfile!,
                        audio with { Codec = plan.Codec, Channels = plan.Channels }))
                {
                    var measuredFallback = CmafCompatibilityProfilePolicy.SelectFallbackAudio(compatibilityProfile!, audio.Channels ?? 2);
                    if (measuredFallback.HasValue)
                    {
                        var browserPlan = CreateAudioPlan(audio, CmafPreferredAudio.Fallback, measuredFallback.Value);
                        if (!string.Equals(browserPlan.Codec, plan.Codec, StringComparison.OrdinalIgnoreCase) ||
                            browserPlan.Channels != plan.Channels)
                        {
                            renditions.Add(new CmafAudioRendition(
                                audio,
                                browserPlan with { Title = CreateAudioTitle(audio, $"{browserPlan.Title} · Browser compatibility") }));
                        }
                    }
                }
            }
        }
        return renditions;
    }

    /// <summary>Creates the video renditions packaged into one shared CMAF presentation.</summary>
    public static IReadOnlyList<CmafVideoPlan> CreateVideoRenditions(
        MediaTrackMetadata? video,
        CmafStreamRequest request,
        bool burnIn,
        SourceDeinterlacePolicy deinterlaceMode = SourceDeinterlacePolicy.Preserve,
        bool alwaysTranscodeVideo = false
    )
    {
        if (!Enum.IsDefined(request.PreferredVideo))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.PreferredVideo, "Unsupported CMAF preferred video.");
        }

        var fallbackTitle = request.Overrides.Enabled && request.Overrides.Video.HasValue
            ? "Override · Fallback H.264"
            : request.PreferredVideo == CmafPreferredVideo.Auto
                ? "Auto · Fallback H.264 (source unverified)"
                : "Fallback H.264";
        var fallback = new CmafVideoPlan(false, "h264", null, fallbackTitle) { MediaTitle = "Fallback H.264" };
        var canSignalSource = !string.Equals(video?.Codec, "hevc", StringComparison.OrdinalIgnoreCase) || CreateHevcCodecString(video) is not null;
        var autoProfile = request.PreferredVideo == CmafPreferredVideo.Auto && CmafCompatibilityProfilePolicy.IsUsable(request.CompatibilityProfile)
            ? request.CompatibilityProfile
            : null;
        var copyRequested = request.PreferredVideo == CmafPreferredVideo.Source ||
            request.PreferredVideo == CmafPreferredVideo.Auto && (autoProfile is null || CmafCompatibilityProfilePolicy.SupportsVideo(autoProfile, video));
        if (alwaysTranscodeVideo ||
            burnIn ||
            CmafDeinterlacePlanner.ShouldDeinterlace(video, deinterlaceMode) ||
            !copyRequested ||
            request.Quality != WebPlayerQuality.AppDefault ||
            !CanCopySourceVideo(video?.Codec) ||
            !canSignalSource)
        {
            return [fallback];
        }

        var sourceTitle = request.Overrides.Enabled && request.Overrides.Video.HasValue
            ? "Override · Source"
            : request.PreferredVideo == CmafPreferredVideo.Auto
                ? "Auto · Source (browser tested)"
                : "Source";
        var source = new CmafVideoPlan(true, video!.Codec, video.BitRate, sourceTitle) { MediaTitle = "Source" };
        return [source];
    }

    /// <summary>Returns whether startup diagnostics identify an unsupported source-audio MP4 muxer tag that can be retried with fallback audio.</summary>
    public static bool ShouldRetryWithFallback(CmafStreamRequest request, MediaTrackMetadata? audio, IEnumerable<string> diagnostics)
    {
        if (request.PreferredAudio is not (CmafPreferredAudio.Source or CmafPreferredAudio.Auto) || !CanCopySourceAudio(audio?.Codec))
        {
            return false;
        }

        var codecDiagnostic = $"codec {audio!.Codec}";
        return diagnostics.Any(line =>
            line.Contains(codecDiagnostic, StringComparison.OrdinalIgnoreCase) &&
            line.Contains("not currently supported in container", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns whether any packaged source-audio codec requires a fallback-only muxer retry.</summary>
    public static bool ShouldRetryWithFallback(CmafStreamRequest request, IEnumerable<MediaTrackMetadata> audioTracks, IEnumerable<string> diagnostics) =>
        request.PreferredAudio is CmafPreferredAudio.Source or CmafPreferredAudio.Auto &&
        audioTracks.Any(audio => ShouldRetryWithFallback(request, audio, diagnostics));

    /// <summary>Returns every text or detected closed-caption source that can be exposed as WebVTT without video encoding.</summary>
    public static IReadOnlyList<MediaTrackMetadata> GetSelectableSubtitles(MediaProbeResult source) =>
        source.Tracks
            .Where(track => track.Type == MediaTrackType.Subtitle && track.SubtitlePresentation == SubtitlePresentation.WebVtt)
            .OrderByDescending(track => track.IsEmbeddedClosedCaptions)
            .ThenBy(track => track.Index)
            .ToArray();

    /// <summary>Creates FFmpeg arguments for one windowed DASH presentation with generated HLS playlists.</summary>
    public static IReadOnlyList<string> CreateArguments(
        VirtualTranscodeProfile profile,
        MediaProbeResult source,
        WebPlayerTrackSelection selection,
        CmafStreamRequest request,
        string manifestPath,
        IReadOnlyDictionary<int, string>? webVttPaths = null,
        bool preferShortEncodedSegments = false,
        bool reducedInputDiscovery = false,
        bool preferShortCopiedSegments = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        var audioRenditions = CreatePresentationAudioRenditions(source, selection.Audio, request, profile);
        var burnIn = selection.SubtitlePresentation == SubtitlePresentation.BurnIn;
        var sourceVideo = source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video);
        var processing = CreateVideoProcessing(profile, source, selection, request);
        var deinterlaceMode = processing?.Deinterlace ?? profile.Deinterlace;
        profile = profile with { Deinterlace = deinterlaceMode };
        var deinterlace = CmafDeinterlacePlanner.ShouldDeinterlace(sourceVideo, deinterlaceMode);
        var videoPlans = CreateVideoRenditions(sourceVideo, request, burnIn, deinterlaceMode, profile.AlwaysTranscodeVideo);
        var shortSegments = videoPlans.Count > 0 &&
            (preferShortCopiedSegments && videoPlans.All(plan => plan.CopySource) ||
             preferShortEncodedSegments && profile.HardwareEncoding.Encoder == HardwareVideoEncoder.Software && videoPlans.All(plan => !plan.CopySource));
        var segmentDuration = shortSegments ? 1 : SegmentDurationSeconds;
        var windowMultiplier = SegmentDurationSeconds / segmentDuration;
        var durationArgument = segmentDuration.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var probeBytes = reducedInputDiscovery ? ReducedInputProbeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) : "2000000";
        List<string> arguments =
        [
            "-hide_banner", "-loglevel", "info",
            "-f", "mpegts", "-analyzeduration", "5000000", "-probesize", probeBytes,
            "-scan_all_pmts", "0",
            "-fflags", "+genpts"
        ];
        if (deinterlace)
        {
            arguments.AddRange(["-copyts", "-start_at_zero"]);
        }
        arguments.AddRange(["-i", "pipe:0"]);

        if (burnIn)
        {
            var input = deinterlace
                ? $"[0:v:0]{CmafDeinterlacePlanner.CreateFilter(deinterlaceMode)}[deinterlaced];[deinterlaced]"
                : "[0:v:0]";
            var filter = request.Quality switch
            {
                WebPlayerQuality.Medium => $"{input}[0:{selection.Subtitle!.Index}]overlay,scale=-2:min(720\\,ih)[v]",
                WebPlayerQuality.Low => $"{input}[0:{selection.Subtitle!.Index}]overlay,scale=-2:min(480\\,ih)[v]",
                _ => $"{input}[0:{selection.Subtitle!.Index}]overlay[v]"
            };
            arguments.AddRange(["-filter_complex", filter, "-map", "[v]"]);
        }
        else
        {
            foreach (var _ in videoPlans)
            {
                arguments.AddRange(["-map", "0:v:0?"]);
            }
        }

        for (var index = 0; index < videoPlans.Count; index++)
        {
            AddVideoArguments(arguments, profile, videoPlans[index], index, request.Quality, burnIn, deinterlace, processing?.GopFrames, durationArgument);
        }
        foreach (var rendition in audioRenditions)
        {
            arguments.AddRange(["-map", rendition.Source.TransportStreamId is { } pid ? $"0:a:i:0x{pid:x}" : $"0:{rendition.Source.Index}"]);
        }
        for (var index = 0; index < audioRenditions.Count; index++)
        {
            AddAudioArguments(arguments, audioRenditions[index], index, profile.Ac4TimestampCompensation);
        }
        arguments.AddRange([
            "-f", "dash",
            "-seg_duration", durationArgument,
            "-frag_duration", durationArgument,
            "-window_size", (ManifestWindowSegments * windowMultiplier).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-extra_window_size", (ExtraWindowSegments * windowMultiplier).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-use_template", "1",
            "-use_timeline", "1",
            "-hls_playlist", "1",
            "-hls_master_name", HlsManifestName,
            "-init_seg_name", "init-$RepresentationID$.mp4",
            "-media_seg_name", "chunk-$RepresentationID$-$Number%05d$.m4s",
            "-adaptation_sets", CreateAdaptationSets(videoPlans.Count, audioRenditions.Count),
            manifestPath
        ]);

        foreach (var subtitle in GetSelectableSubtitles(source).Where(track => !track.IsEmbeddedClosedCaptions))
        {
            if (webVttPaths is null || !webVttPaths.TryGetValue(subtitle.Index, out var webVttPath) || string.IsNullOrWhiteSpace(webVttPath))
            {
                throw new ArgumentException($"A contained WebVTT path is required for subtitle stream {subtitle.Index}.", nameof(webVttPaths));
            }
            arguments.AddRange(["-map", $"0:{subtitle.Index}", "-c:s", "webvtt", "-f", "webvtt", "-y", webVttPath]);
        }

        var outputArguments = HardwareVideoEncodingPlanner.Apply(
            arguments, profile.HardwareEncoding, preserveMinimumKeyframeInterval: profile.HardwareEncoding.Encoder == HardwareVideoEncoder.Qsv).ToList();
        var encoder = HardwareVideoEncodingPlanner.GetVideoEncoder(outputArguments);
        // Watch serves captions through WebVTT; do not copy broadcast A53 payloads into these encoders' SEI buffers.
        if (encoder == "h264_qsv")
        {
            outputArguments.InsertRange(outputArguments.IndexOf(encoder) + 1, ["-a53cc:v:0", "0"]);
        }
        else if (encoder == "h264_vaapi")
        {
            outputArguments.InsertRange(outputArguments.IndexOf(encoder) + 1, ["-sei:v:0", "-a53_cc"]);
        }
        return outputArguments;
    }

    /// <summary>Resolves effective filtering and cadence without making hardware selection alone force video encoding.</summary>
    public static CmafVideoProcessingSnapshot? CreateVideoProcessing(VirtualTranscodeProfile profile, MediaProbeResult source, WebPlayerTrackSelection selection, CmafStreamRequest request)
    {
        var video = source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video);
        var plans = CreateVideoRenditions(video, request, selection.SubtitlePresentation == SubtitlePresentation.BurnIn, profile.Deinterlace, profile.AlwaysTranscodeVideo);
        if (plans.All(plan => plan.CopySource))
        {
            return null;
        }
        var qsv = profile.HardwareEncoding.Encoder == HardwareVideoEncoder.Qsv;
        var automatic = qsv && video?.ScanType == VideoScanType.Interlaced && profile.Deinterlace == SourceDeinterlacePolicy.Preserve;
        var mode = automatic ? SourceDeinterlacePolicy.SourceFieldRate : profile.Deinterlace;
        var deinterlace = CmafDeinterlacePlanner.ShouldDeinterlace(video, mode);
        var rate = video?.FrameRate is { IsUsable: true } usable ? usable : null;
        if (deinterlace && mode == SourceDeinterlacePolicy.SourceFieldRate)
        {
            rate = rate?.Double();
        }
        var calculatedGop = rate is null ? 0 : decimal.Ceiling((decimal)rate.Numerator * SegmentDurationSeconds / rate.Denominator);
        var knownGop = calculatedGop is > 0 and <= int.MaxValue;
        return new(deinterlace ? mode : SourceDeinterlacePolicy.Preserve, automatic, rate, qsv ? knownGop ? (int)calculatedGop : 120 : null, qsv && !knownGop);
    }

    /// <summary>Reports effective processing once at producer startup, independently of viewer attachments.</summary>
    public static void ReportVideoProcessing(CmafVideoProcessingSnapshot? processing, ILogger logger)
    {
        if (processing?.AutomaticDeinterlace == true)
        {
            logger.LogInformation("QSV CMAF output automatically deinterlaces confirmed interlaced video at source field rate; the saved Preserve setting is unchanged.");
        }
        if (processing?.UnknownGopRate == true)
        {
            logger.LogWarning("QSV CMAF output has no usable frame rate for segment scheduling; retaining a bounded {GopFrames}-frame GOP without timestamp-forced keyframes.", processing.GopFrames);
        }
    }

    /// <summary>Creates a stable identity from shared media metadata and the effective initial and permitted startup-retry plans.</summary>
    public static string CreatePlanKey(
        VirtualTranscodeProfile profile,
        MediaProbeResult source,
        WebPlayerTrackSelection selection,
        CmafStreamRequest request,
        bool extractEmbeddedCaptions = false,
        bool preferShortEncodedSegments = false,
        bool reducedInputDiscovery = false,
        bool preferShortCopiedSegments = false
    )
    {
        var subtitlePaths = GetSelectableSubtitles(source).ToDictionary(
            subtitle => subtitle.Index,
            subtitle => $"captions-{subtitle.Index}.vtt");
        IReadOnlyList<string> Plan(VirtualTranscodeProfile output, CmafStreamRequest playback, bool reduced = false) =>
            CreateArguments(output, source, selection, playback, DashManifestName, subtitlePaths, preferShortEncodedSegments, reduced, preferShortCopiedSegments);

        var arguments = Plan(profile, request, reducedInputDiscovery);
        List<IReadOnlyList<string>> plans = [arguments];
        if (reducedInputDiscovery)
        {
            plans.Add(Plan(profile, request));
        }
        var audioRetry = request.PreferredAudio is CmafPreferredAudio.Source or CmafPreferredAudio.Auto &&
            CreatePresentationAudioRenditions(source, selection.Audio, request, profile).Any(rendition => rendition.Plan.CopySource);
        var fallbackRequest = request with
        {
            PreferredAudio = CmafPreferredAudio.Fallback,
            Overrides = request.Overrides with { Audio = CmafPreferredAudio.Fallback }
        };
        if (audioRetry)
        {
            plans.Add(Plan(profile, fallbackRequest));
        }
        var hardware = profile.HardwareEncoding;
        if (hardware.AllowSoftwareFallback && hardware.Encoder != HardwareVideoEncoder.Software &&
            HardwareVideoEncodingPlanner.GetVideoEncoder(arguments) == HardwareVideoEncodingPlanner.GetEncoderName(hardware.Encoder))
        {
            var software = profile with { HardwareEncoding = new() };
            plans.Add(Plan(software, request));
            if (audioRetry)
            {
                plans.Add(Plan(software, fallbackRequest));
            }
        }
        var canonical = JsonSerializer.Serialize(new
        {
            ExtractEmbeddedCaptions = extractEmbeddedCaptions,
            Plans = plans,
            SourceVideoCodec = HardwareVideoEncodingPlanner.GetVideoEncoder(arguments) == "copy"
                ? CreateHevcCodecString(source.Tracks.FirstOrDefault(track => track.Type == MediaTrackType.Video))
                : null,
            Subtitles = GetSelectableSubtitles(source).Select(track => new { track.Index, track.Language, track.Title, track.IsEmbeddedClosedCaptions })
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static void AddAudioArguments(List<string> arguments, CmafAudioRendition rendition, int outputIndex, bool ac4TimestampCompensation)
    {
        var plan = rendition.Plan;
        var streamSpecifier = $":a:{outputIndex}";
        if (plan.CopySource)
        {
            arguments.AddRange([$"-c{streamSpecifier}", "copy"]);
            if (string.Equals(plan.Codec, "aac", StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange([
                    $"-bsf{streamSpecifier}", "aac_adtstoasc",
                    $"-tag{streamSpecifier}", "mp4a"
                ]);
            }
            else if (string.Equals(plan.Codec, "ac3", StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange([$"-tag{streamSpecifier}", "ac-3"]);
            }
            else if (string.Equals(plan.Codec, "eac3", StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange([$"-tag{streamSpecifier}", "ec-3"]);
            }
        }
        else
        {
            arguments.AddRange([
                $"-c{streamSpecifier}", plan.Codec,
                $"-b{streamSpecifier}", $"{plan.BitRate!.Value / 1_000}k",
                $"-ac{streamSpecifier}", plan.Channels!.Value.ToString()
            ]);
            AudioResamplePlanner.AddArguments(arguments, rendition.Source.Codec, outputIndex, ac4TimestampCompensation, plan.SampleRate!.Value);
        }
        arguments.AddRange([$"-metadata:s{streamSpecifier}", $"title={CreateAudioTitle(rendition.Source, plan.MediaTitle)}"]);
        if (!string.IsNullOrWhiteSpace(rendition.Source.Language))
        {
            arguments.AddRange([$"-metadata:s{streamSpecifier}", $"language={rendition.Source.Language}"]);
        }
    }

    private static string CreateAudioTitle(MediaTrackMetadata audio, string renditionTitle)
    {
        return string.Join(
            " · ",
            new[] { $"Audio #{audio.Index}", audio.Language, audio.Title, renditionTitle }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string CreateAdaptationSets(int videoCount, int audioCount)
    {
        var videoStreams = string.Join(',', Enumerable.Range(0, videoCount));
        var adaptationSets = new List<string> { $"id=0,streams={videoStreams}" };
        adaptationSets.AddRange(
            Enumerable.Range(0, audioCount)
                .Select(index => $"id={index + 1},streams={videoCount + index}"));
        return string.Join(' ', adaptationSets);
    }

    private static string EscapeHlsAttribute(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static Dictionary<long, long> ExpandSegmentStarts(System.Xml.Linq.XElement timeline, long startNumber, IReadOnlySet<long> requestedNumbers)
    {
        var starts = new Dictionary<long, long>();
        var segmentNumber = startNumber;
        long? segmentStart = null;
        var maximumRequested = requestedNumbers.Max();
        foreach (var segment in timeline.Elements(timeline.Name.Namespace + "S"))
        {
            var duration = ParseRequiredPositiveLong(segment.Attribute("d"), "segment duration");
            segmentStart = ParseOptionalLong(segment.Attribute("t")) ?? segmentStart
                ?? throw new InvalidOperationException("The first DASH timeline segment must define its start time.");
            var repeat = ParseOptionalLong(segment.Attribute("r")) ?? 0;
            var count = repeat < 0 ? maximumRequested - segmentNumber + 1 : repeat + 1;
            for (var index = 0L; index < count && segmentNumber <= maximumRequested; index++)
            {
                if (requestedNumbers.Contains(segmentNumber))
                {
                    starts[segmentNumber] = segmentStart.Value;
                }
                segmentNumber++;
                segmentStart += duration;
            }
        }
        return starts;
    }

    private static long ParseRequiredPositiveLong(System.Xml.Linq.XAttribute? attribute, string name)
    {
        var value = ParseOptionalLong(attribute);
        return value is > 0 ? value.Value : throw new InvalidOperationException($"DASH {name} must be positive.");
    }

    private static long ParseRequiredNonNegativeLong(System.Xml.Linq.XAttribute? attribute, string name)
    {
        var value = ParseOptionalLong(attribute);
        return value is >= 0 ? value.Value : throw new InvalidOperationException($"DASH {name} must be non-negative.");
    }

    private static long? ParseOptionalLong(System.Xml.Linq.XAttribute? attribute) =>
        long.TryParse(attribute?.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static bool TryParseCmafFragment(string value, out int representationId, out long segmentNumber)
    {
        representationId = -1;
        segmentNumber = -1;
        var fileName = Uri.TryCreate(value, UriKind.Absolute, out var uri)
            ? Path.GetFileName(uri.AbsolutePath)
            : Path.GetFileName(value);
        if (!fileName.StartsWith("chunk-", StringComparison.Ordinal) || !fileName.EndsWith(".m4s", StringComparison.Ordinal))
        {
            return false;
        }

        var name = fileName.AsSpan(6, fileName.Length - 10);
        Span<Range> components = stackalloc Range[3];
        return name.Split(components, '-', StringSplitOptions.RemoveEmptyEntries) == 2
            && int.TryParse(name[components[0]], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out representationId)
            && long.TryParse(name[components[1]], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out segmentNumber);
    }

    private static HlsFragmentLine[] ParseHlsFragments(IReadOnlyList<string> lines)
    {
        var fragments = new List<HlsFragmentLine>();
        double? duration = null;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index].Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var durationText = line.AsSpan(8).TrimEnd(',');
                duration = double.TryParse(
                    durationText,
                    System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsedDuration)
                    ? parsedDuration
                    : null;
                continue;
            }

            if (duration is not null && TryParseCmafFragment(line, out var representationId, out var segmentNumber))
            {
                fragments.Add(new HlsFragmentLine(index, representationId, segmentNumber, duration.Value));
                duration = null;
            }
        }
        return [.. fragments];
    }

    private sealed record HlsFragmentLine(int LineIndex, int RepresentationId, long SegmentNumber, double DurationSeconds);

    private static void AddVideoArguments(
        List<string> arguments,
        VirtualTranscodeProfile profile,
        CmafVideoPlan plan,
        int outputIndex,
        WebPlayerQuality quality,
        bool burnIn,
        bool deinterlace,
        int? qsvGopFrames,
        string segmentDuration
    )
    {
        var streamSpecifier = $":v:{outputIndex}";
        if (plan.CopySource)
        {
            arguments.AddRange([$"-c{streamSpecifier}", "copy", $"-metadata:s{streamSpecifier}", $"title={plan.MediaTitle}"]);
            if (string.Equals(plan.Codec, "h264", StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange([$"-tag{streamSpecifier}", "avc1"]);
            }
            else if (string.Equals(plan.Codec, "hevc", StringComparison.OrdinalIgnoreCase))
            {
                arguments.AddRange([$"-tag{streamSpecifier}", "hvc1"]);
            }
            return;
        }

        var maximumBitRate = WebVideoTranscodePlanner.GetMaximumBitRate(profile, quality) / 1_000_000;
        var crf = quality switch
        {
            WebPlayerQuality.Medium => 23,
            WebPlayerQuality.Low => 25,
            _ => profile.VideoQuality
        };
        arguments.AddRange([
            $"-c{streamSpecifier}", "libx264", $"-preset{streamSpecifier}", profile.VideoPreset.ToString().ToLowerInvariant(),
            .. SoftwareVideoEncodingPlanner.CreateLowLatencyArguments(outputIndex), "-crf", crf.ToString(),
            $"-maxrate{streamSpecifier}", $"{maximumBitRate}M", $"-bufsize{streamSpecifier}", $"{maximumBitRate * 2}M",
            $"-profile{streamSpecifier}", "high", $"-level{streamSpecifier}", "4.2", $"-pix_fmt{streamSpecifier}", "yuv420p",
            "-flags", "+cgop", qsvGopFrames is null ? "-g" : $"-g{streamSpecifier}", (qsvGopFrames ?? 120).ToString(System.Globalization.CultureInfo.InvariantCulture),
            qsvGopFrames is null ? "-keyint_min" : $"-keyint_min{streamSpecifier}", (qsvGopFrames ?? 60).ToString(System.Globalization.CultureInfo.InvariantCulture), "-sc_threshold", "0"
        ]);
        if (qsvGopFrames is null)
        {
            // Relative targets avoid DASH skipping cuts at fractional rates; QSV instead schedules keyframes by GOP.
            arguments.AddRange([$"-force_key_frames{streamSpecifier}", $"expr:if(isnan(prev_forced_t),1,gte(t,prev_forced_t+{segmentDuration}))"]);
        }
        arguments.AddRange([$"-metadata:s{streamSpecifier}", $"title={plan.MediaTitle}"]);
        if (burnIn)
        {
            if (deinterlace)
            {
                arguments.AddRange([$"-fps_mode{streamSpecifier}", "passthrough"]);
            }
            return;
        }

        List<string> filters = [];
        if (deinterlace)
        {
            filters.Add(CmafDeinterlacePlanner.CreateFilter(profile.Deinterlace));
        }
        if (quality is WebPlayerQuality.Medium or WebPlayerQuality.Low)
        {
            filters.Add(quality == WebPlayerQuality.Medium ? "scale=-2:min(720\\,ih)" : "scale=-2:min(480\\,ih)");
        }
        if (filters.Count > 0)
        {
            arguments.AddRange([$"-filter{streamSpecifier}", string.Join(',', filters)]);
        }
        if (deinterlace)
        {
            arguments.AddRange([$"-fps_mode{streamSpecifier}", "passthrough"]);
        }
    }
}
