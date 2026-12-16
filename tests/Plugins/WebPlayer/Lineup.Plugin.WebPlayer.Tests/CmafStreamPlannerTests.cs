using Lineup.Core.Common.Streaming;
using Lineup.Plugin.WebPlayer.FFmpeg;
using Xunit;

namespace Lineup.Plugin.WebPlayer.Tests;

/// <summary>
/// Verifies shared CMAF DASH/HLS planning.
/// </summary>
public class CmafStreamPlannerTests
{
    /// <summary>Verifies software CMAF encoding enables frame threading without imposing a thread count or changing quality.</summary>
    [Theory]
    [InlineData("mpeg2video", CmafPreferredVideo.Source)]
    [InlineData("h264", CmafPreferredVideo.Fallback)]
    public void CreateArguments_SoftwareFrameThreading_PreservesAutomaticThreadsAndQuality(string codec, CmafPreferredVideo preferred)
    {
        // Arrange
        var source = Source("aac") with { Tracks = [Track(0, MediaTrackType.Video, codec), Source("aac").Tracks[1]] };
        var profile = new VirtualTranscodeProfile { VideoQuality = 19, MaximumVideoBitRateMbps = 7 };
        var request = new CmafStreamRequest { PreferredVideo = preferred };
        var selection = CmafStreamPlanner.SelectTracks(source, request);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");

        // Assert
        AssertOption(arguments, "-c:v:0", "libx264");
        AssertOption(arguments, "-x264-params:v:0", "sliced-threads=0");
        Assert.Single(arguments, argument => argument.StartsWith("-x264-params", StringComparison.Ordinal));
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("-threads", StringComparison.Ordinal));
        AssertOption(arguments, "-tune:v:0", "zerolatency");
        AssertOption(arguments, "-preset:v:0", "veryfast");
        AssertOption(arguments, "-crf", "19");
        AssertOption(arguments, "-maxrate:v:0", "7M");
        AssertOption(arguments, "-bufsize:v:0", "14M");
    }

    /// <summary>Verifies only opted-in encoded AC-4 renditions receive timestamp compensation and all encoded renditions retain 48 kHz output.</summary>
    [Theory]
    [InlineData("ac4", CmafPreferredAudio.Fallback, CmafFallbackAudio.Ac3, false)]
    [InlineData("ac4", CmafPreferredAudio.Fallback, CmafFallbackAudio.Ac3, true)]
    [InlineData("AC4", CmafPreferredAudio.Fallback, CmafFallbackAudio.Eac3, true)]
    [InlineData("ac4", CmafPreferredAudio.Fallback, CmafFallbackAudio.AacStereo, true)]
    [InlineData("ac4", CmafPreferredAudio.Source, CmafFallbackAudio.Ac3, false)]
    [InlineData("ac4", CmafPreferredAudio.Source, CmafFallbackAudio.Ac3, true)]
    public void Ac4Resampling_AppliesOnlyToEncodedAc4Renditions(string sourceCodec, CmafPreferredAudio preferred, CmafFallbackAudio fallback, bool compensate)
    {
        // Arrange
        var source = Source("aac") with
        {
            Tracks = [Track(0, MediaTrackType.Video, "h264"), Track(3, MediaTrackType.Audio, "aac"), Track(7, MediaTrackType.Audio, sourceCodec) with { SampleRate = 46_034, Channels = 6 }]
        };
        var request = new CmafStreamRequest { PreferredAudio = preferred, FallbackAudio = fallback };
        var profile = new VirtualTranscodeProfile { Ac4Audio = OutputAudioPolicy.Copy, Ac4TimestampCompensation = compensate };
        var selection = CmafStreamPlanner.SelectTracks(source, request);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");

        // Assert
        Assert.DoesNotContain("-filter:a:0", arguments);
        if (preferred == CmafPreferredAudio.Source)
        {
            AssertOption(arguments, "-c:a:1", "copy");
            Assert.DoesNotContain("-filter:a:1", arguments);
            Assert.DoesNotContain("-ar:a:1", arguments);
        }
        else
        {
            AssertOption(arguments, "-ar:a:1", "48000");
            AssertOption(arguments, "-ar:a:0", "48000");
            Assert.Single(arguments, argument => argument == "-ar:a:1");
        }
        if (compensate && preferred != CmafPreferredAudio.Source)
        {
            AssertOption(arguments, "-filter:a:1", "aresample=async=1");
        }
        else
        {
            Assert.DoesNotContain("-filter:a:1", arguments);
        }
        Assert.DoesNotContain("-filter:a:7", arguments);
    }

    /// <summary>Verifies the HEVC default applies only to effective HEVC video and never overrides an explicit video choice.</summary>
    [Theory]
    [InlineData("h264", true, null, "copy")]
    [InlineData("hevc", true, null, "libx264")]
    [InlineData("HEVC", true, null, "libx264")]
    [InlineData("hevc", false, null, "copy")]
    [InlineData("h264", true, CmafPreferredVideo.Fallback, "libx264")]
    [InlineData("hevc", true, CmafPreferredVideo.Source, "copy")]
    [InlineData("h264", true, CmafPreferredVideo.Source, "copy")]
    public void ApplyTopologyProfile_EffectiveCodec_PreservesVideoPolicy(string codec, bool convertHevc, CmafPreferredVideo? videoOverride, string encoder)
    {
        // Arrange
        var source = Source("aac") with
        {
            Tracks = [Track(0, MediaTrackType.Video, codec) with { ScanType = VideoScanType.Progressive, Profile = "Main 10", Level = 123 }, Source("aac").Tracks[1]]
        };
        var profile = new VirtualTranscodeProfile { ConvertHevcToH264 = convertHevc };
        var request = CmafStreamPlanner.ApplyOverrides(new CmafStreamRequest
        {
            PreferredVideo = CmafPreferredVideo.Source,
            Overrides = new CmafStreamOverrides { Enabled = videoOverride.HasValue, Video = videoOverride }
        });

        // Act
        var effective = CmafStreamPlanner.ApplyTopologyProfile(request, profile, source);
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, CmafStreamPlanner.SelectTracks(source, effective), effective, "manifest.mpd");

        // Assert
        AssertOption(arguments, "-c:v:0", encoder);
        Assert.Equal(videoOverride ?? (convertHevc && string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase) ? CmafPreferredVideo.Fallback : CmafPreferredVideo.Source),
            effective.PreferredVideo);
        Assert.Equal(videoOverride ?? CmafPreferredVideo.Source, request.PreferredVideo);
    }

    /// <summary>Verifies unknown and absent video do not trigger an HEVC-specific presentation default.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyTopologyProfile_UnknownOrAbsentVideo_PreservesRequest(bool hasVideo)
    {
        // Arrange
        var source = new MediaProbeResult(hasVideo ? [Track(0, MediaTrackType.Video, "unknown")] : [], null);
        var request = new CmafStreamRequest();

        // Act
        var effective = CmafStreamPlanner.ApplyTopologyProfile(request, new VirtualTranscodeProfile { ConvertHevcToH264 = true }, source);

        // Assert
        Assert.Same(request, effective);
    }

    /// <summary>Encoded renditions use preceding-keyframe-relative targets; source copies never receive forced keyframes.</summary>
    [Theory]
    [InlineData(CmafPreferredVideo.Source)]
    [InlineData(CmafPreferredVideo.Fallback)]
    public void CreateArguments_KeyframeCadence_PreservesCopiesAndAvoidsAbsoluteRounding(CmafPreferredVideo preferred)
    {
        // Arrange
        var source = Source("aac");
        var request = new CmafStreamRequest { PreferredVideo = preferred };
        var selection = CmafStreamPlanner.SelectTracks(source, request);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, request, "manifest.mpd");

        // Assert
        Assert.DoesNotContain("expr:gte(t,n_forced*2)", arguments);
        var forced = arguments.Select((argument, index) => (argument, index))
            .Where(item => item.argument.StartsWith("-force_key_frames", StringComparison.Ordinal)).ToArray();
        if (preferred == CmafPreferredVideo.Fallback)
        {
            Assert.NotEmpty(forced);
        }
        foreach (var item in forced)
        {
            Assert.Equal("expr:if(isnan(prev_forced_t),1,gte(t,prev_forced_t+2))", arguments[item.index + 1]);
            var codecOption = "-c" + item.argument["-force_key_frames".Length..];
            AssertOption(arguments, codecOption, "libx264");
        }
        if (preferred == CmafPreferredVideo.Source)
        {
            AssertOption(arguments, "-c:v:0", "copy");
            Assert.DoesNotContain("-force_key_frames:v:0", arguments);
            Assert.DoesNotContain(arguments, argument => argument.StartsWith("-x264-params", StringComparison.Ordinal));
        }
    }

    /// <summary>Verifies viewer identity does not split otherwise identical output plans or mutate the original request.</summary>
    [Theory]
    [InlineData("viewer-a", "viewer-b")]
    [InlineData(null, "viewer-b")]
    [InlineData("", null)]
    public void CreatePlanKey_DifferentViewers_ShareIdenticalPlan(string? firstClient, string? secondClient)
    {
        // Arrange
        var source = Source("aac");
        var profile = new VirtualTranscodeProfile();
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var first = new CmafStreamRequest { ClientId = firstClient };
        var second = first with { ClientId = secondClient };

        // Act
        var firstKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, first);
        var secondKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, second);

        // Assert
        Assert.Equal(firstKey, secondKey);
        Assert.Equal(64, firstKey.Length);
        Assert.Equal(firstClient, first.ClientId);
        Assert.Equal(secondClient, second.ClientId);
        Assert.Equal(firstKey, CmafStreamPlanner.CreatePlanKey(profile, source, selection, first));
        Assert.Equal(
            CmafStreamPlanner.CreateArguments(profile, source, selection, first, "manifest.mpd"),
            CmafStreamPlanner.CreateArguments(profile, source, selection, second, "manifest.mpd"));
    }

    /// <summary>Verifies browser identity, protocol and Auto versus Override labels do not split equivalent encoded media.</summary>
    [Fact]
    public void CreatePlanKey_EquivalentResolvedPolicies_SharesMediaWithoutLosingViewerDiagnostics()
    {
        // Arrange
        var source = Source("ac3");
        var profile = new VirtualTranscodeProfile { HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Amf } };
        var automatic = CmafStreamPlanner.ApplyOverrides(new CmafStreamRequest
        {
            CompatibilityProfile = CreateAacOnlyCompatibilityProfile(),
            Overrides = new() { Enabled = true, Quality = WebPlayerQuality.High, FallbackAudio = CmafFallbackAudio.AacStereo, Protocol = CmafPlaybackProtocol.Hls }
        });
        var manual = CmafStreamPlanner.ApplyOverrides(automatic with
        {
            CompatibilityProfile = automatic.CompatibilityProfile! with { BrowserIdentity = "another-browser", CompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1) },
            Overrides = automatic.Overrides with { Audio = CmafPreferredAudio.Fallback, Video = CmafPreferredVideo.Source, Protocol = CmafPlaybackProtocol.Dash }
        });
        var selection = CmafStreamPlanner.SelectTracks(source, automatic);

        // Act
        var automaticKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, automatic);
        var manualKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, manual);
        var automaticRenditions = CmafStreamPlanner.CreatePresentationAudioRenditions(source, selection.Audio, automatic, profile);
        var manualRenditions = CmafStreamPlanner.CreatePresentationAudioRenditions(source, selection.Audio, manual, profile);
        const string manifest = "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,NAME=\"audio_1\",URI=\"audio.m3u8\"";
        var automaticManifest = CmafStreamPlanner.RewriteManifestAudioLabels(manifest, automaticRenditions);
        var manualManifest = CmafStreamPlanner.RewriteManifestAudioLabels(manifest, manualRenditions);

        // Assert
        Assert.Equal(automaticKey, manualKey);
        Assert.Equal(
            CmafStreamPlanner.CreateArguments(profile, source, selection, automatic, "manifest.mpd"),
            CmafStreamPlanner.CreateArguments(profile, source, selection, manual, "manifest.mpd"));
        Assert.Contains("Auto", Assert.Single(automaticRenditions).Plan.Title, StringComparison.Ordinal);
        Assert.Contains("Override", Assert.Single(manualRenditions).Plan.Title, StringComparison.Ordinal);
        Assert.Equal(automaticManifest, manualManifest);
        Assert.Contains("Fallback AAC Stereo", automaticManifest, StringComparison.Ordinal);
        Assert.DoesNotContain("Auto", automaticManifest, StringComparison.Ordinal);
        Assert.DoesNotContain("Override", manualManifest, StringComparison.Ordinal);
    }

    /// <summary>Verifies equal initial media cannot bypass differing source-audio or software-encoder startup fallback contracts.</summary>
    [Theory]
    [InlineData("audio")]
    [InlineData("hardware")]
    [InlineData("software-quality")]
    [InlineData("software-cadence")]
    public void CreatePlanKey_DifferentPermittedFallbacks_RemainIsolated(string change)
    {
        // Arrange
        var source = Source("aac");
        var profile = new VirtualTranscodeProfile
        {
            HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Amf, AllowSoftwareFallback = true }
        };
        var request = new CmafStreamRequest { PreferredVideo = CmafPreferredVideo.Fallback };
        var selection = CmafStreamPlanner.SelectTracks(source, request);
        var changedRequest = change == "audio" ? request with { FallbackAudio = CmafFallbackAudio.Ac3 } : request;
        var changedProfile = change switch
        {
            "hardware" => profile with { HardwareEncoding = profile.HardwareEncoding with { AllowSoftwareFallback = false } },
            "software-quality" => profile with { VideoQuality = profile.VideoQuality + 1 },
            _ => profile
        };

        // Act
        var baseline = CmafStreamPlanner.CreatePlanKey(profile, source, selection, request);
        var changed = CmafStreamPlanner.CreatePlanKey(changedProfile, source, selection, changedRequest, preferShortEncodedSegments: change == "software-cadence");

        // Assert
        Assert.Equal(
            CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd"),
            CmafStreamPlanner.CreateArguments(changedProfile, source, selection, changedRequest, "manifest.mpd", preferShortEncodedSegments: change == "software-cadence"));
        Assert.NotEqual(baseline, changed);
    }

    /// <summary>Verifies removing viewer identity does not collapse incompatible media or topology plans.</summary>
    [Theory]
    [InlineData("quality")]
    [InlineData("video")]
    [InlineData("audio")]
    [InlineData("subtitle")]
    [InlineData("profile")]
    [InlineData("deinterlace")]
    [InlineData("source")]
    public void CreatePlanKey_DifferentMediaPlans_RemainIsolated(string change)
    {
        // Arrange
        var source = Source("aac") with
        {
            Tracks =
            [
                Track(0, MediaTrackType.Video, change == "profile" ? "mpeg2video" : "h264") with
                {
                    ScanType = change == "deinterlace" ? VideoScanType.Interlaced : VideoScanType.Progressive
                },
                Track(1, MediaTrackType.Audio, "aac") with { Channels = 2 },
                Track(2, MediaTrackType.Subtitle, "hdmv_pgs_subtitle") with { SubtitlePresentation = SubtitlePresentation.BurnIn }
            ]
        };
        var profile = new VirtualTranscodeProfile();
        var request = new CmafStreamRequest { ClientId = "same-viewer" };
        var selection = CmafStreamPlanner.SelectTracks(source, request);
        var baseline = CmafStreamPlanner.CreatePlanKey(profile, source, selection, request);
        switch (change)
        {
            case "quality": request = request with { Quality = WebPlayerQuality.Low }; break;
            case "video": request = request with { PreferredVideo = CmafPreferredVideo.Fallback }; break;
            case "audio": request = request with { PreferredAudio = CmafPreferredAudio.Fallback, FallbackAudio = CmafFallbackAudio.Ac3 }; break;
            case "subtitle": request = request with { SubtitleTrack = 2 }; break;
            case "profile": profile = profile with { MaximumVideoBitRateMbps = 13 }; break;
            case "deinterlace": profile = profile with { Deinterlace = SourceDeinterlacePolicy.SourceFrameRate }; break;
            case "source": source = source with { Tracks = source.Tracks.Select(track => track.Type == MediaTrackType.Video ? track with { Codec = "hevc" } : track).ToArray() }; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        // Act
        var changed = CmafStreamPlanner.CreatePlanKey(profile, source, CmafStreamPlanner.SelectTracks(source, request), request);

        // Assert
        Assert.NotEqual(baseline, changed);
    }

    /// <summary>Verifies the reusable key separates every output-affecting request plan.</summary>
    [Fact]
    public void CreatePlanKey_IncompatibleRequests_DoNotShare()
    {
        // Arrange
        var profile = new VirtualTranscodeProfile { MaximumVideoBitRateMbps = 13 };
        var source = Source("ac3");
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var baseline = new CmafStreamRequest { PreferredAudio = CmafPreferredAudio.Source };
        var fallback = baseline with { PreferredAudio = CmafPreferredAudio.Fallback, FallbackAudio = CmafFallbackAudio.Eac3 };
        var overridden = baseline with
        {
            Overrides = new CmafStreamOverrides
            {
                Enabled = true,
                Audio = CmafPreferredAudio.Fallback,
                FallbackAudio = CmafFallbackAudio.Ac3
            }
        };
        var compatibility = baseline with
        {
            CompatibilityProfile = CreateAacOnlyCompatibilityProfile()
        };

        // Act
        var baselineKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, baseline);
        var fallbackKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, fallback);
        var overrideKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, CmafStreamPlanner.ApplyOverrides(overridden));
        var compatibilityKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, compatibility);

        // Assert
        Assert.NotEqual(baselineKey, fallbackKey);
        Assert.NotEqual(baselineKey, overrideKey);
        Assert.NotEqual(fallbackKey, overrideKey);
        Assert.NotEqual(baselineKey, compatibilityKey);
    }

    /// <summary>Verifies the effective topology video settings control the concrete CMAF FFmpeg plan.</summary>
    [Fact]
    public void CreateArguments_TopologyProfile_ControlsVideoEncoding()
    {
        // Arrange
        var profile = new VirtualTranscodeProfile
        {
            Deinterlace = SourceDeinterlacePolicy.SourceFrameRate,
            VideoPreset = VideoEncoderPreset.Fast,
            VideoQuality = 18,
            MaximumVideoBitRateMbps = 17
        };
        var source = Source("aac") with
        {
            Tracks = Source("aac").Tracks.Select(track =>
                track.Type == MediaTrackType.Video ? track with { ScanType = VideoScanType.Interlaced } : track).ToArray()
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var request = new CmafStreamRequest { PreferredVideo = CmafPreferredVideo.Fallback };

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");

        // Assert
        AssertOption(arguments, "-preset:v:0", "fast");
        AssertOption(arguments, "-crf", "18");
        AssertOption(arguments, "-maxrate:v:0", "17M");
        AssertOption(arguments, "-filter:v:0", "bwdif=mode=send_frame:parity=auto:deint=interlaced");
        Assert.DoesNotContain("3M", arguments);
    }

    /// <summary>
    /// Verifies one DASH muxer emits both protocols over shared two-second fragmented MP4 media.
    /// </summary>
    [Fact]
    public void CreateArguments_DefaultPresentation_UsesSharedDashAndHlsFragments()
    {
        // Arrange
        var source = Source("aac");
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, new CmafStreamRequest(), "manifest.mpd");

        // Assert
        AssertOptionValue(arguments, "-f", "mpegts");
        AssertOptionValue(arguments, "-f", "dash");
        AssertOption(arguments, "-hls_playlist", "1");
        AssertOption(arguments, "-seg_duration", "2");
        AssertOption(arguments, "-frag_duration", "2");
        AssertOption(arguments, "-window_size", "10");
        AssertOption(arguments, "-init_seg_name", "init-$RepresentationID$.mp4");
        AssertOption(arguments, "-media_seg_name", "chunk-$RepresentationID$-$Number%05d$.m4s");
        AssertOption(arguments, "-analyzeduration", "5000000");
        AssertOption(arguments, "-probesize", "2000000");
        AssertOption(arguments, "-scan_all_pmts", "0");
        AssertOption(arguments, "-tag:v:0", "avc1");
        Assert.DoesNotContain("-streaming", arguments);
        Assert.DoesNotContain("-ldash", arguments);
        Assert.Equal("manifest.mpd", arguments[^1]);
    }

    /// <summary>Verifies shorter software-encoded segments retain the same nominal history without changing source-copy cadence.</summary>
    [Theory]
    [InlineData(true, HardwareVideoEncoder.Software, "1", "20", "10")]
    [InlineData(false, HardwareVideoEncoder.Software, "2", "10", "5")]
    [InlineData(true, HardwareVideoEncoder.Qsv, "2", "10", "5")]
    public void CreateArguments_DirectSource_ChangesCadenceOnlyWhenSoftwareEncoding(bool encode, HardwareVideoEncoder encoder, string duration, string window, string extra)
    {
        // Arrange
        var source = Source("aac");
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var profile = new VirtualTranscodeProfile { AlwaysTranscodeVideo = encode, HardwareEncoding = new() { Encoder = encoder } };
        var request = new CmafStreamRequest();

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd", preferShortEncodedSegments: true);

        // Assert
        AssertOption(arguments, "-seg_duration", duration);
        AssertOption(arguments, "-frag_duration", duration);
        AssertOption(arguments, "-window_size", window);
        AssertOption(arguments, "-extra_window_size", extra);
        if (encode && encoder == HardwareVideoEncoder.Software)
        {
            AssertOption(arguments, "-force_key_frames:v:0", "expr:if(isnan(prev_forced_t),1,gte(t,prev_forced_t+1))");
        }

        else
        {
            Assert.DoesNotContain("-force_key_frames:v:0", arguments);
        }
    }

    /// <summary>Verifies Link can request shorter copy fragments without affecting encoded video or the presentation history.</summary>
    [Theory]
    [InlineData(false, "1", "20")]
    [InlineData(true, "2", "10")]
    public void CreateArguments_LinkSource_ChangesCadenceOnlyWhenCopyingVideo(bool encode, string duration, string window)
    {
        // Arrange
        var source = Source("aac");
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var request = new CmafStreamRequest();
        var profile = new VirtualTranscodeProfile { AlwaysTranscodeVideo = encode };

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd", preferShortCopiedSegments: true);
        var standardKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, request);
        var linkKey = CmafStreamPlanner.CreatePlanKey(profile, source, selection, request, preferShortCopiedSegments: true);

        // Assert
        AssertOption(arguments, "-seg_duration", duration);
        AssertOption(arguments, "-frag_duration", duration);
        AssertOption(arguments, "-window_size", window);
        if (encode)
        {
            Assert.Equal(standardKey, linkKey);
        }
        else
        {
            AssertOption(arguments, "-c:v:0", "copy");
            Assert.DoesNotContain("-force_key_frames:v:0", arguments);
            Assert.NotEqual(standardKey, linkKey);
        }
    }

    /// <summary>Verifies reduced input discovery changes only the initial byte budget and distinguishes the shared startup plan.</summary>
    [Fact]
    public void CreatePlanKey_ReducedInputDiscovery_DoesNotShareTheStandardStartupPlan()
    {
        // Arrange
        var source = Source("ac4");
        var profile = new VirtualTranscodeProfile();
        var request = new CmafStreamRequest();
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var standard = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");
        var reduced = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd", reducedInputDiscovery: true);

        // Assert
        AssertOption(standard, "-probesize", "2000000");
        AssertOption(reduced, "-probesize", "512000");
        Assert.Equal(standard.Select(argument => argument == "2000000" ? "512000" : argument), reduced);
        Assert.NotEqual(CmafStreamPlanner.CreatePlanKey(profile, source, selection, request),
            CmafStreamPlanner.CreatePlanKey(profile, source, selection, request, reducedInputDiscovery: true));
    }

    /// <summary>
    /// Verifies AC-4 is explicitly eligible for source copy without fallback normalization.
    /// </summary>
    [Fact]
    public void CreateAudioPlan_Ac4Source_CopiesSource()
    {
        // Arrange
        var audio = Source("ac4").Tracks[1] with { Channels = 12, SampleRate = 46_034 };

        // Act
        var plan = CmafStreamPlanner.CreateAudioPlan(audio, CmafPreferredAudio.Source, CmafFallbackAudio.AacStereo);

        // Assert
        Assert.True(plan.CopySource);
        Assert.Equal("ac4", plan.Codec);
        Assert.Equal(12, plan.Channels);
        Assert.Equal(46_034, plan.SampleRate);
    }

    /// <summary>
    /// Verifies eligible source audio is copied without continuously encoding an unused fallback rendition.
    /// </summary>
    [Fact]
    public void CreateAudioRenditions_Ac4Source_ProducesOnlySource()
    {
        // Arrange
        var audio = Source("ac4").Tracks[1] with { Channels = 6, SampleRate = 48_000 };

        // Act
        var renditions = CmafStreamPlanner.CreateAudioRenditions(audio, CmafPreferredAudio.Source, CmafFallbackAudio.Ac3);

        // Assert
        var source = Assert.Single(renditions);
        Assert.True(source.CopySource);
        Assert.Equal("ac4", source.Codec);
    }

    /// <summary>
    /// Verifies an explicit fallback preference omits an otherwise eligible source-copy rendition.
    /// </summary>
    [Fact]
    public void CreateAudioRenditions_FallbackPreference_ProducesOnlyConfiguredFallback()
    {
        // Arrange
        var audio = Source("ac4").Tracks[1];

        // Act
        var rendition = Assert.Single(CmafStreamPlanner.CreateAudioRenditions(audio, CmafPreferredAudio.Fallback, CmafFallbackAudio.Eac3));

        // Assert
        Assert.False(rendition.CopySource);
        Assert.Equal("eac3", rendition.Codec);
    }

    /// <summary>
    /// Verifies the effective AC-4 topology policy selects the configured CMAF fallback codec.
    /// </summary>
    [Theory]
    [InlineData(OutputAudioPolicy.Ac3, CmafFallbackAudio.Ac3)]
    [InlineData(OutputAudioPolicy.Eac3, CmafFallbackAudio.Eac3)]
    public void ApplyTopologyProfile_Ac4Source_UsesAc4Policy(OutputAudioPolicy policy, CmafFallbackAudio fallback)
    {
        // Arrange
        var audio = Source("ac4").Tracks[1];
        var profile = new VirtualTranscodeProfile
        {
            Audio = OutputAudioPolicy.Copy,
            Ac4Audio = policy
        };

        // Act
        var request = CmafStreamPlanner.ApplyTopologyProfile(new CmafStreamRequest(), profile, Source("ac4"), audio);

        // Assert
        Assert.Equal(CmafPreferredAudio.Fallback, request.PreferredAudio);
        Assert.Equal(fallback, request.FallbackAudio);
    }

    /// <summary>
    /// Verifies AC-4 copy remains available when the effective topology profile explicitly selects source audio.
    /// </summary>
    [Fact]
    public void ApplyTopologyProfile_Ac4CopyPolicy_PreservesSourcePreference()
    {
        // Arrange
        var request = new CmafStreamRequest { PreferredAudio = CmafPreferredAudio.Source };
        var profile = new VirtualTranscodeProfile
        {
            Audio = OutputAudioPolicy.Ac3,
            Ac4Audio = OutputAudioPolicy.Copy
        };

        // Act
        var effective = CmafStreamPlanner.ApplyTopologyProfile(request, profile, Source("ac4"), Source("ac4").Tracks[1]);

        // Assert
        Assert.Equal(CmafPreferredAudio.Source, effective.PreferredAudio);
        Assert.Null(effective.FallbackAudio);
    }

    /// <summary>
    /// Verifies an explicit browser audio override retains precedence over the AC-4 topology policy.
    /// </summary>
    [Fact]
    public void ApplyTopologyProfile_Ac4BrowserOverride_PreservesOverride()
    {
        // Arrange
        var request = new CmafStreamRequest
        {
            PreferredAudio = CmafPreferredAudio.Source,
            Overrides = new CmafStreamOverrides
            {
                Enabled = true,
                Audio = CmafPreferredAudio.Source
            }
        };
        var profile = new VirtualTranscodeProfile { Ac4Audio = OutputAudioPolicy.Ac3 };

        // Act
        var effective = CmafStreamPlanner.ApplyTopologyProfile(request, profile, Source("ac4"), Source("ac4").Tracks[1]);

        // Assert
        Assert.Equal(CmafPreferredAudio.Source, effective.PreferredAudio);
        Assert.Null(effective.FallbackAudio);
    }

    /// <summary>
    /// Verifies Watch can package AAC on the first attempt without treating unknown support as a rejection.
    /// </summary>
    [Theory]
    [InlineData("ac3", null, false, false, "aac", false)]
    [InlineData("eac3", null, false, false, "aac", false)]
    [InlineData("ac4", OutputAudioPolicy.Ac3, false, false, "aac", false)]
    [InlineData("ac3", null, null, false, "ac3", true)]
    [InlineData("ac3", null, true, false, "ac3", true)]
    [InlineData("ac3", null, false, true, "ac3", true)]
    public void CreatePresentationAudioRenditions_BrowserAudioHints_OnlyReplaceRejectedDolbyPlans(
        string sourceCodec, OutputAudioPolicy? ac4Policy, bool? ac3Support, bool manualOverride, string outputCodec, bool copy)
    {
        // Arrange
        var source = Source(sourceCodec);
        var audio = source.Tracks[1];
        var request = new CmafStreamRequest
        {
            BrowserAudioSupport = new CmafBrowserAudioSupport(Aac: true, Ac3: ac3Support, Eac3: false),
            Overrides = new CmafStreamOverrides { Enabled = manualOverride, Audio = CmafPreferredAudio.Source }
        };
        var profile = ac4Policy is { } policy ? new VirtualTranscodeProfile { Ac4Audio = policy } : new VirtualTranscodeProfile();

        // Act
        var rendition = Assert.Single(CmafStreamPlanner.CreatePresentationAudioRenditions(source, audio, request, profile));

        // Assert
        Assert.Equal(outputCodec, rendition.Plan.Codec);
        Assert.Equal(copy, rendition.Plan.CopySource);
    }

    /// <summary>
    /// Verifies incomplete AC-4 probe metadata is normalized by the effective fallback policy before CMAF muxing.
    /// </summary>
    [Fact]
    public void CreateArguments_IncompleteAc4Metadata_UsesConfiguredFallback()
    {
        // Arrange
        var source = Source("ac4") with
        {
            Tracks =
            [
                Track(0, MediaTrackType.Video, "hevc"),
                Track(1, MediaTrackType.Audio, "ac4")
            ]
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var profile = new VirtualTranscodeProfile { Ac4Audio = OutputAudioPolicy.Ac3 };
        var request = CmafStreamPlanner.ApplyTopologyProfile(new CmafStreamRequest(), profile, source, selection.Audio);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");

        // Assert
        AssertOption(arguments, "-c:a:0", "ac3");
        AssertOption(arguments, "-ac:a:0", "2");
        AssertOption(arguments, "-ar:a:0", "48000");
        Assert.DoesNotContain("copy", arguments.Where((_, index) => index > 0 && arguments[index - 1] == "-c:a:0"));
    }

    /// <summary>
    /// Verifies eligible HEVC source video is copied without paying for an unused H.264 encode.
    /// </summary>
    [Fact]
    public void CreateArguments_HevcSource_MapsOnlySource()
    {
        // Arrange
        var source = Source("aac") with
        {
            Tracks =
            [
                Track(0, MediaTrackType.Video, "hevc") with { BitRate = 12_000_000, Profile = "Main 10", Level = 123 },
                Track(1, MediaTrackType.Audio, "aac") with { Channels = 2 }
            ]
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, new CmafStreamRequest(), "manifest.mpd");

        // Assert
        Assert.Single(arguments.Select((argument, index) => (argument, index)), item => item.argument == "-map" && arguments[item.index + 1] == "0:v:0?");
        AssertOption(arguments, "-c:v:0", "copy");
        AssertOption(arguments, "-tag:v:0", "hvc1");
        AssertOption(arguments, "-metadata:s:v:0", "title=Source");
        Assert.DoesNotContain("-c:v:1", arguments);
        Assert.DoesNotContain("title=Fallback H.264", arguments);
    }

    /// <summary>
    /// Verifies explicit fallback video omits the otherwise eligible HEVC source rendition.
    /// </summary>
    [Fact]
    public void CreateVideoRenditions_FallbackPreference_ProducesOnlyH264()
    {
        // Arrange
        var video = Track(0, MediaTrackType.Video, "hevc") with { BitRate = 12_000_000, Profile = "Main 10", Level = 123 };
        var request = new CmafStreamRequest { PreferredVideo = CmafPreferredVideo.Fallback };

        // Act
        var rendition = Assert.Single(CmafStreamPlanner.CreateVideoRenditions(video, request, burnIn: false));

        // Assert
        Assert.False(rendition.CopySource);
        Assert.Equal("h264", rendition.Codec);
        Assert.Equal("Fallback H.264", rendition.Title);
    }

    /// <summary>
    /// Verifies confirmed interlaced video forces H.264 and composes deinterlacing before scaling.
    /// </summary>
    [Fact]
    public void CreateArguments_InterlacedSource_DeinterlacesBeforeScaling()
    {
        // Arrange
        var source = Source("aac") with
        {
            Tracks =
            [
                Track(0, MediaTrackType.Video, "h264") with { ScanType = VideoScanType.Interlaced },
                Track(1, MediaTrackType.Audio, "aac") with { Channels = 2 }
            ]
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var profile = new VirtualTranscodeProfile { Deinterlace = SourceDeinterlacePolicy.SourceFieldRate };
        var request = new CmafStreamRequest { Quality = WebPlayerQuality.Medium };

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");

        // Assert
        AssertOption(arguments, "-c:v:0", "libx264");
        AssertOption(arguments, "-x264-params:v:0", "sliced-threads=0");
        AssertOption(arguments, "-filter:v:0", "bwdif=mode=send_field:parity=auto:deint=interlaced,scale=-2:min(720\\,ih)");
        Assert.Contains("-copyts", arguments);
        Assert.Contains("-start_at_zero", arguments);
        AssertOption(arguments, "-fps_mode:v:0", "passthrough");
    }

    /// <summary>Verifies subtitle burn-in preserves deinterlaced video timestamps.</summary>
    [Fact]
    public void CreateArguments_InterlacedBurnIn_PreservesVideoTimestamps()
    {
        // Arrange
        var source = new MediaProbeResult(
        [
            Track(0, MediaTrackType.Video, "h264") with { ScanType = VideoScanType.Interlaced },
            Track(1, MediaTrackType.Audio, "aac") with { Channels = 2 },
            Track(2, MediaTrackType.Subtitle, "dvb_subtitle") with { SubtitlePresentation = SubtitlePresentation.BurnIn }
        ],
        null);
        var selection = new WebPlayerTrackSelection(source.Tracks[1], source.Tracks[2]);
        var profile = new VirtualTranscodeProfile { Deinterlace = SourceDeinterlacePolicy.SourceFrameRate };

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(
            profile,
            source,
            selection,
            new CmafStreamRequest(),
            "manifest.mpd",
            new Dictionary<int, string> { [2] = "captions-2.vtt" });

        // Assert
        Assert.Contains("-copyts", arguments);
        Assert.Contains("-start_at_zero", arguments);
        AssertOption(arguments, "-fps_mode:v:0", "passthrough");
        Assert.Contains(arguments, argument => argument.Contains("bwdif=mode=send_frame", StringComparison.Ordinal));
        AssertOption(arguments, "-x264-params:v:0", "sliced-threads=0");
    }

    /// <summary>
    /// Verifies HEVC source metadata produces the RFC 6381 codec string required by browser manifests.
    /// </summary>
    [Theory]
    [InlineData("Main", 120, "hvc1.1.6.L120")]
    [InlineData("Main 10", 123, "hvc1.2.4.L123")]
    [InlineData("Main 10", 153, "hvc1.2.4.L153")]
    public void CreateHevcCodecString_KnownProfileAndLevel_ReturnsBrowserCodec(string profile, int level, string expected)
    {
        // Arrange
        var video = Track(0, MediaTrackType.Video, "hevc") with { Profile = profile, Level = level };

        // Act
        var codec = CmafStreamPlanner.CreateHevcCodecString(video);

        // Assert
        Assert.Equal(expected, codec);
    }

    /// <summary>Verifies combined DASH rewriting preserves whitespace, labels, codecs and untouched snapshots.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TryRewriteDashManifest_CompleteSnapshot_MatchesSeparateRewrites(bool audioLabels, bool hevc)
    {
        // Arrange
        const string manifest = "<?xml version=\"1.0\"?>\r\n<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\">\r\n<!-- keep --> <Period>"
            + "<AdaptationSet contentType=\"audio\"><Representation codecs=\"\" /></AdaptationSet></Period>\r\n</MPD>\r\n";
        var source = Track(1, MediaTrackType.Audio, "aac") with { Language = "eng" };
        CmafAudioRendition[] renditions = audioLabels ? [new(source, new(true, "aac", 2, null, 48000, "Source"))] : [];
        var expected = CmafStreamPlanner.RewriteManifestAudioLabels(manifest, renditions);
        if (hevc)
        {
            expected = CmafStreamPlanner.RewriteManifestCodecs(expected, "hvc1.2.4.L123");
        }

        // Act
        var complete = CmafStreamPlanner.TryRewriteDashManifest(manifest, renditions, hevc ? "hvc1.2.4.L123" : null, out var rewritten);

        // Assert
        Assert.True(complete);
        Assert.Equal(expected, rewritten);
        if (!audioLabels && !hevc)
        {
            Assert.Same(manifest, rewritten);
        }
    }

    /// <summary>Verifies formatted video-only DASH does not allocate whitespace nodes just to validate the snapshot.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("hvc1.2.4.L123")]
    public void TryRewriteDashManifest_NoAudio_MatchesValidationAllocation(string? codec)
    {
        // Arrange
        const string dash = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
              <Period>
                <AdaptationSet contentType="video">
                  <Representation id="0" codecs="">
                    <SegmentTemplate timescale="1000" startNumber="1">
                      <SegmentTimeline>
                        <S t="0" d="2000" />
                      </SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        string Validate()
        {
            if (!CmafStreamPlanner.IsDashManifestComplete(dash))
            {
                throw new InvalidOperationException("The formatted DASH fixture is invalid.");
            }
            return codec is null ? dash : CmafStreamPlanner.RewriteManifestCodecs(dash, codec);
        }
        string Rewrite() => CmafStreamPlanner.TryRewriteDashManifest(dash, [], codec, out var output)
            ? output : throw new InvalidOperationException("The formatted DASH fixture is invalid.");
        for (var index = 0; index < 128; index++)
        {
            _ = Validate();
            _ = Rewrite();
        }
        const int count = 256;

        // Act
        var baseline = Measure(Validate);
        var actual = Measure(Rewrite);

        // Assert
        Assert.Equal(Validate(), Rewrite());
        Assert.InRange(actual, 1, baseline + 64 * count);

        static long Measure(Func<string> run)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < count; index++)
            {
                _ = run();
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    /// <summary>Verifies invalid or incomplete DASH remains retryable for both combined request paths.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" \r\n")]
    [InlineData("<MPD")]
    [InlineData("<MPD />")]
    [InlineData("<Other xmlns=\"urn:mpeg:dash:schema:mpd:2011\" />")]
    [InlineData("<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\"><Period></MPD>")]
    public void TryRewriteManifest_IncompleteSnapshot_PreservesRetryableResult(string manifest)
    {
        // Arrange
        const string playlist = "#EXTM3U\n#EXTINF:2,\nchunk-0-00001.m4s";

        // Act
        var dashComplete = CmafStreamPlanner.TryRewriteDashManifest(manifest, [], null, out var dash);
        var hlsComplete = CmafStreamPlanner.TryRewriteHlsProgramDateTimes(playlist, manifest, out var hls);

        // Assert
        Assert.False(dashComplete);
        Assert.False(hlsComplete);
        Assert.Same(manifest, dash);
        Assert.Same(playlist, hls);
    }

    /// <summary>Verifies span fragment parsing preserves URI, empty-delimiter, whitespace and numeric rules.</summary>
    [Theory]
    [InlineData("chunk-0-00001.m4s", true)]
    [InlineData("chunk--0--00001-.m4s", true)]
    [InlineData("  chunk-0-00001.m4s  ", true)]
    [InlineData("https://example.invalid/path/chunk-0-00001.m4s?token=1#part", true)]
    [InlineData("path/chunk-0-00001.m4s", true)]
    [InlineData("chunk-+0-00001.m4s", false)]
    [InlineData("chunk-0-+1.m4s", false)]
    [InlineData("chunk-0- 1.m4s", false)]
    [InlineData("chunk-0-1-extra.m4s", false)]
    [InlineData("chunk-2147483648-1.m4s", false)]
    [InlineData("chunk-0-9223372036854775808.m4s", false)]
    [InlineData("chunk-.m4s", false)]
    [InlineData("chunk---.m4s", false)]
    [InlineData("chunk-0-00001.M4S", false)]
    [InlineData("chunk-0-00001.m4s?token=1", false)]
    public void RewriteHlsProgramDateTimes_FragmentGrammar_PreservesAcceptedForms(string fragment, bool recognized)
    {
        // Arrange
        const string oldDate = "#EXT-X-PROGRAM-DATE-TIME:2000-01-01T00:00:00.000Z";
        const string newDate = "#EXT-X-PROGRAM-DATE-TIME:2026-10-06T05:42:40.000Z";
        const string dash = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" availabilityStartTime="2026-10-06T05:42:38.000Z">
              <Period><AdaptationSet><SegmentTemplate timescale="1000" startNumber="1">
                <SegmentTimeline><S t="2000" d="2000" r="-1" /></SegmentTimeline>
              </SegmentTemplate><Representation id="0" /></AdaptationSet></Period>
            </MPD>
            """;
        var playlist = $"#EXTM3U\r\n#EXTINF:2.000,\r\n{oldDate}\r\n{fragment}\r\n";

        // Act
        var complete = CmafStreamPlanner.TryRewriteHlsProgramDateTimes(playlist, dash, out var rewritten);
        var standalone = CmafStreamPlanner.RewriteHlsProgramDateTimes(playlist, dash);

        // Assert
        Assert.True(complete);
        Assert.Equal(recognized ? playlist.Replace(oldDate, newDate, StringComparison.Ordinal) : playlist, rewritten);
        Assert.Equal(standalone, rewritten);
    }

    /// <summary>Verifies complete but unusable timeline snapshots preserve fallback and explicit error behavior.</summary>
    [Theory]
    [InlineData("availability", false)]
    [InlineData("anchor", false)]
    [InlineData("program-date", false)]
    [InlineData("timescale", true)]
    [InlineData("representations", true)]
    public void TryRewriteHlsProgramDateTimes_TimelineConditions_PreservesBehavior(string condition, bool throws)
    {
        // Arrange
        var dash = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" availabilityStartTime="2026-10-06T05:42:38Z">
              <Period><AdaptationSet><Representation id="0"><SegmentTemplate timescale="1000" startNumber="1">
                <SegmentTimeline><S t="2000" d="2000" /></SegmentTimeline>
              </SegmentTemplate></Representation></AdaptationSet></Period>
            </MPD>
            """;
        var playlist = "#EXTM3U\n#EXTINF:2,\n#EXT-X-PROGRAM-DATE-TIME:2000-01-01T00:00:00Z\nchunk-0-00001.m4s\n";
        switch (condition)
        {
            case "availability":
                dash = dash.Replace("2026-10-06T05:42:38Z", "invalid", StringComparison.Ordinal);
                break;
            case "anchor":
                dash = dash.Replace("startNumber=\"1\"", "startNumber=\"2\"", StringComparison.Ordinal);
                break;
            case "program-date":
                playlist = playlist.Replace("#EXT-X-PROGRAM-DATE-TIME:2000-01-01T00:00:00Z\n", "", StringComparison.Ordinal);
                break;
            case "timescale":
                dash = dash.Replace("timescale=\"1000\"", "timescale=\"0\"", StringComparison.Ordinal);
                break;
            case "representations":
                playlist += "#EXTINF:2,\n#EXT-X-PROGRAM-DATE-TIME:2000-01-01T00:00:00Z\nchunk-1-00001.m4s";
                break;
        }

        // Act
        var rewritten = "";
        var exception = Record.Exception(() => CmafStreamPlanner.TryRewriteHlsProgramDateTimes(playlist, dash, out rewritten));

        // Assert
        if (throws)
        {
            Assert.IsType<InvalidOperationException>(exception);
        }
        else
        {
            Assert.Null(exception);
            Assert.Same(playlist, rewritten);
        }
    }

    /// <summary>Verifies combined requests avoid a second XML parse without retaining mutable state across requests.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryRewriteManifest_WarmedRequests_ReducesAllocation(bool hls)
    {
        // Arrange
        const string dash = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" availabilityStartTime="2026-10-06T05:42:38Z">
              <Period><AdaptationSet contentType="audio"><Representation id="0" codecs="">
                <SegmentTemplate timescale="1000" startNumber="1"><SegmentTimeline><S t="2000" d="2000" /></SegmentTimeline></SegmentTemplate>
              </Representation></AdaptationSet></Period>
            </MPD>
            """;
        const string playlist = "#EXTM3U\n#EXTINF:2,\n#EXT-X-PROGRAM-DATE-TIME:2000-01-01T00:00:00Z\nchunk-0-00001.m4s";
        CmafAudioRendition[] renditions = [new(Track(1, MediaTrackType.Audio, "aac"), new(true, "aac", 2, null, 48000, "Source"))];
        string Rewrite(bool combined)
        {
            if (combined)
            {
                if (hls)
                {
                    return CmafStreamPlanner.TryRewriteHlsProgramDateTimes(playlist, dash, out var rewritten) ? rewritten : throw new InvalidOperationException();
                }
                return CmafStreamPlanner.TryRewriteDashManifest(dash, renditions, "hvc1.2.4.L123", out var manifest) ? manifest : throw new InvalidOperationException();
            }
            if (!CmafStreamPlanner.IsDashManifestComplete(dash))
            {
                throw new InvalidOperationException();
            }
            return hls ? CmafStreamPlanner.RewriteHlsProgramDateTimes(playlist, dash)
                : CmafStreamPlanner.RewriteManifestCodecs(CmafStreamPlanner.RewriteManifestAudioLabels(dash, renditions), "hvc1.2.4.L123");
        }
        for (var index = 0; index < 128; index++)
        {
            _ = Rewrite(false);
            _ = Rewrite(true);
        }
        const int count = 256;
        var expected = Rewrite(false);

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
        {
            _ = Rewrite(false);
        }
        var separateBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var actual = "";
        for (var index = 0; index < count; index++)
        {
            actual = Rewrite(true);
        }
        var combinedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.Equal(expected, actual);
        Assert.InRange(combinedBytes, 1, separateBytes * 85 / 100);
        if (!hls)
        {
            Assert.Single(System.Xml.Linq.XDocument.Parse(actual).Descendants(), element => element.Name.LocalName == "Label");
        }
    }

    /// <summary>
    /// Verifies omitted FFmpeg HEVC codec values are supplied in both DASH and HLS manifests.
    /// </summary>
    [Fact]
    public void RewriteManifestCodecs_EmptyHevcValue_InsertsBrowserCodec()
    {
        // Arrange
        const string manifest = "<Representation codecs=\"\" />\n#EXT-X-STREAM-INF:CODECS=\",mp4a.40.2\"";

        // Act
        var rewritten = CmafStreamPlanner.RewriteManifestCodecs(manifest, "hvc1.2.4.L123");

        // Assert
        Assert.Contains("codecs=\"hvc1.2.4.L123\"", rewritten, StringComparison.Ordinal);
        Assert.Contains("CODECS=\"hvc1.2.4.L123,mp4a.40.2\"", rewritten, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies HLS audio and video program dates are derived from their shared DASH presentation timeline.
    /// </summary>
    [Fact]
    public void RewriteHlsProgramDateTimes_OffsetRepresentations_UsesMediaTimestamps()
    {
        // Arrange
        const string dash = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" availabilityStartTime="2026-10-06T05:42:38.169Z">
              <Period>
                <AdaptationSet>
                  <Representation id="0">
                    <SegmentTemplate timescale="60000" startNumber="2">
                      <SegmentTimeline><S t="174174" d="120120" /></SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        const string playlist = """
            #EXTM3U
            #EXTINF:2.002000,
            #EXT-X-PROGRAM-DATE-TIME:2026-10-06T05:42:38.000Z
            chunk-0-00001.m4s
            #EXTINF:2.002000,
            #EXT-X-PROGRAM-DATE-TIME:2026-10-06T05:42:40.002Z
            chunk-0-00002.m4s
            """;

        // Act
        var rewritten = CmafStreamPlanner.RewriteHlsProgramDateTimes(playlist, dash);

        // Assert
        Assert.Contains("#EXT-X-PROGRAM-DATE-TIME:2026-10-06T05:42:39.070Z", rewritten, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-PROGRAM-DATE-TIME:2026-10-06T05:42:41.072Z", rewritten, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies the sole source label is inserted into DASH and HLS manifests.
    /// </summary>
    [Fact]
    public void RewriteManifestAudioLabels_FfmpegDefaults_InsertsRenditionMetadata()
    {
        // Arrange
        const string dash = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"><Period>
            <AdaptationSet contentType="video"><Representation id="0" /></AdaptationSet>
            <AdaptationSet contentType="audio" lang="eng"><Representation id="1" /></AdaptationSet>
            </Period></MPD>
            """;
        const string hls = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="group_A1",NAME="audio_1",DEFAULT=YES,URI="media_1.m3u8"
            """;
        var source = Source("ac3") with
        {
            Tracks = [Track(0, MediaTrackType.Video, "h264"), Track(1, MediaTrackType.Audio, "ac3") with { Language = "eng" }]
        };
        var renditions = CmafStreamPlanner.CreatePresentationAudioRenditions(
            source,
            source.Tracks[1],
            CmafPreferredAudio.Source,
            CmafFallbackAudio.AacStereo);

        // Act
        var rewrittenDash = CmafStreamPlanner.RewriteManifestAudioLabels(dash, renditions);
        var rewrittenHls = CmafStreamPlanner.RewriteManifestAudioLabels(hls, renditions);

        // Assert
        Assert.Contains("<Label>Audio #1 · eng · Source</Label>", rewrittenDash, StringComparison.Ordinal);
        Assert.Contains("NAME=\"Audio #1 · eng · Source\",LANGUAGE=\"eng\"", rewrittenHls, StringComparison.Ordinal);
        Assert.DoesNotContain("Fallback", rewrittenDash, StringComparison.Ordinal);
        Assert.DoesNotContain("Fallback", rewrittenHls, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies a topology-forced AC-3 rendition retains the configured output while adding a browser-compatible AAC rendition.
    /// </summary>
    [Fact]
    public void CreatePresentationAudioRenditions_UnsupportedTopologyAc3_AddsMeasuredBrowserFallback()
    {
        // Arrange
        var source = Source("ac4") with
        {
            Tracks = [Track(0, MediaTrackType.Video, "hevc"), Track(1, MediaTrackType.Audio, "ac4") with { Channels = 12 }]
        };
        var compatibilityProfile = CreateAacOnlyCompatibilityProfile();

        // Act
        var renditions = CmafStreamPlanner.CreatePresentationAudioRenditions(
            source,
            source.Tracks[1],
            CmafPreferredAudio.Fallback,
            CmafFallbackAudio.Ac3,
            compatibilityProfile);

        // Assert
        Assert.Collection(
            renditions,
            rendition =>
            {
                Assert.Equal("ac3", rendition.Plan.Codec);
                Assert.Equal(6, rendition.Plan.Channels);
            },
            rendition =>
            {
                Assert.Equal("aac", rendition.Plan.Codec);
                Assert.Equal(8, rendition.Plan.Channels);
                Assert.Contains("Browser compatibility", rendition.Plan.Title, StringComparison.Ordinal);
            });
    }

    /// <summary>Verifies topology-aware presentation planning still rejects an invalid fallback even when there are no audio tracks.</summary>
    [Fact]
    public void CreateArguments_TopologyWithoutAudio_RejectsInvalidFallback()
    {
        // Arrange
        var source = new MediaProbeResult([Track(0, MediaTrackType.Video, "h264")], null);
        var selection = WebPlayerTrackPlanner.SelectTracks(source, null, null);
        var request = new CmafStreamRequest { FallbackAudio = (CmafFallbackAudio)int.MaxValue };

        // Act
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, request, "manifest.mpd"));

        // Assert
        Assert.Equal("request", exception.ParamName);
    }

    /// <summary>Verifies Auto keeps supported source audio and adds browser compatibility only alongside the topology-converted track.</summary>
    [Theory]
    [InlineData(1, "copy", "ac3", "aac")]
    [InlineData(4, "ac3", "aac", "copy")]
    public void CreateArguments_MixedAudioTopology_AutoKeepsPerTrackBrowserFallbacks(int selectedAudio, string firstEncoder, string secondEncoder, string thirdEncoder)
    {
        // Arrange
        var source = Source("aac") with
        {
            Tracks =
            [
                Track(0, MediaTrackType.Video, "h264"),
                Track(1, MediaTrackType.Audio, "aac") with { Channels = 2 },
                Track(4, MediaTrackType.Audio, "ac4") with { Channels = 8 }
            ]
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, selectedAudio, null);
        var request = new CmafStreamRequest { PreferredAudio = CmafPreferredAudio.Auto, CompatibilityProfile = CreateAacOnlyCompatibilityProfile() };
        var profile = new VirtualTranscodeProfile { Audio = OutputAudioPolicy.Copy, Ac4Audio = OutputAudioPolicy.Ac3 };

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(profile, source, selection, request, "manifest.mpd");
        var snapshot = ActiveStreamPlanFactory.CreateCmaf("session", "audio-policy", DateTime.UnixEpoch, source, source, selection, request, profile);

        // Assert
        AssertOption(arguments, "-c:a:0", firstEncoder);
        AssertOption(arguments, "-c:a:1", secondEncoder);
        AssertOption(arguments, "-c:a:2", thirdEncoder);
        Assert.DoesNotContain("-c:a:3", arguments);
        Assert.Equal(["aac", "ac3", "aac"], snapshot.VirtualOutput!.Tracks.Where(track => track.Type == MediaTrackType.Audio).Select(track => track.Codec));
        Assert.Single(snapshot.VirtualOutput!.Tracks, track => track.RenditionTitle?.Contains("Browser compatibility", StringComparison.Ordinal) == true);
        Assert.Equal(selectedAudio == 1 ? [1, 2, 3] : new int?[] { 3, 1, 2 },
            snapshot.VirtualOutput.Tracks.Where(track => track.Type == MediaTrackType.Audio).Select(track => track.BitRateStreamId));
    }

    /// <summary>
    /// Verifies an AC-4 MP4 tag failure requests one fallback-only startup retry.
    /// </summary>
    [Fact]
    public void ShouldRetryWithFallback_Ac4ContainerTagFailure_ReturnsTrue()
    {
        // Arrange
        var audio = Source("ac4").Tracks[1];
        var diagnostics = new[] { "[mp4] Could not find tag for codec ac4 in stream #0, codec not currently supported in container" };

        // Act
        var retry = CmafStreamPlanner.ShouldRetryWithFallback(new CmafStreamRequest { PreferredAudio = CmafPreferredAudio.Source }, audio, diagnostics);

        // Assert
        Assert.True(retry);
    }

    /// <summary>
    /// Verifies unrelated conversion failures do not silently remove the requested source rendition.
    /// </summary>
    [Fact]
    public void ShouldRetryWithFallback_UnrelatedFailure_ReturnsFalse()
    {
        // Arrange
        var audio = Source("ac4").Tracks[1];

        // Act
        var retry = CmafStreamPlanner.ShouldRetryWithFallback(
            new CmafStreamRequest { PreferredAudio = CmafPreferredAudio.Source },
            audio,
            ["Error while decoding video stream"]);

        // Assert
        Assert.False(retry);
    }

    /// <summary>
    /// Verifies FFmpeg maps a compatible Dolby source once without an unused fallback encoder.
    /// </summary>
    [Theory]
    [InlineData(null, "0:1")]
    [InlineData(0x32, "0:a:i:0x32")]
    public void CreateArguments_Ac4Source_MapsOnlySourceAudio(int? transportStreamId, string expectedMap)
    {
        // Arrange
        var source = Source("ac4");
        source = source with { Tracks = source.Tracks.Select(track => track.Type == MediaTrackType.Audio ? track with { TransportStreamId = transportStreamId } : track).ToArray() };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, new CmafStreamRequest(), "manifest.mpd");

        // Assert
        Assert.Equal(["0:v:0?", expectedMap], arguments.Where((_, index) => index > 0 && arguments[index - 1] == "-map"));
        AssertOption(arguments, "-c:a:0", "copy");
        AssertOption(arguments, "-metadata:s:a:0", "title=Audio #1 · Source");
        Assert.DoesNotContain("-c:a:1", arguments);
    }

    /// <summary>Verifies copied Dolby audio replaces MPEG-TS stream tags with MP4 codec tags.</summary>
    [Theory]
    [InlineData("ac3", "ac-3")]
    [InlineData("eac3", "ec-3")]
    public void CreateArguments_DolbySourceCopy_UsesMp4CodecTag(string codec, string expectedTag)
    {
        // Arrange
        var source = Source(codec);
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, new CmafStreamRequest(), "manifest.mpd");

        // Assert
        AssertOption(arguments, "-c:a:0", "copy");
        AssertOption(arguments, "-tag:a:0", expectedTag);
    }

    /// <summary>
    /// Verifies every compatible source audio track is mapped exactly once.
    /// </summary>
    [Fact]
    public void CreateArguments_MultipleAudioTracks_MapsEachSourceOnce()
    {
        // Arrange
        var source = Source("ac3") with
        {
            Tracks =
            [
                Track(0, MediaTrackType.Video, "h264"),
                Track(1, MediaTrackType.Audio, "ac3") with { Channels = 6, Language = "eng" },
                Track(2, MediaTrackType.Audio, "ac3") with { Channels = 2, Language = "spa" }
            ]
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, new CmafStreamRequest(), "manifest.mpd");

        // Assert
        Assert.Equal(1, arguments.Select((argument, index) => (argument, index)).Count(item => item.argument == "-map" && arguments[item.index + 1] == "0:1"));
        Assert.Equal(1, arguments.Select((argument, index) => (argument, index)).Count(item => item.argument == "-map" && arguments[item.index + 1] == "0:2"));
        AssertOptionValue(arguments, "-metadata:s:a:0", "language=eng");
        AssertOptionValue(arguments, "-metadata:s:a:1", "language=spa");
        Assert.Contains("title=Audio #1 · eng · Source", arguments);
        Assert.Contains("title=Audio #2 · spa · Source", arguments);
        Assert.DoesNotContain(arguments, argument => argument.Contains("Fallback", StringComparison.Ordinal));
        AssertOption(arguments, "-adaptation_sets", "id=0,streams=0 id=1,streams=1 id=2,streams=2");
    }

    /// <summary>
    /// Verifies codec-based fallback choices produce the expected FFmpeg encoder, bitrate, channels, and title.
    /// </summary>
    [Theory]
    [InlineData(CmafFallbackAudio.Eac3, "eac3", "640k", "6", "title=Fallback EAC3")]
    [InlineData(CmafFallbackAudio.Ac3, "ac3", "448k", "6", "title=Fallback AC3")]
    public void CreateArguments_DolbyFallback_UsesSelectedProfile(CmafFallbackAudio fallback, string codec, string bitRate, string channels, string title)
    {
        // Arrange
        var source = Source("ac4") with
        {
            Tracks = [Track(0, MediaTrackType.Video, "h264"), Track(1, MediaTrackType.Audio, "ac4") with { Channels = 8 }]
        };
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);
        var request = new CmafStreamRequest { PreferredAudio = CmafPreferredAudio.Fallback, FallbackAudio = fallback };

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(new VirtualTranscodeProfile(), source, selection, request, "manifest.mpd");

        // Assert
        AssertOption(arguments, "-c:a:0", codec);
        AssertOption(arguments, "-b:a:0", bitRate);
        AssertOption(arguments, "-ac:a:0", channels);
        AssertOption(arguments, "-metadata:s:a:0", title.Replace("title=", "title=Audio #1 · ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies fallback profiles apply their codec-specific channel limits and bitrates.
    /// </summary>
    [Theory]
    [InlineData(CmafFallbackAudio.Eac3, "eac3", 6, 640_000)]
    [InlineData(CmafFallbackAudio.Ac3, "ac3", 6, 448_000)]
    [InlineData(CmafFallbackAudio.AacUpTo7Point1, "aac", 8, 512_000)]
    [InlineData(CmafFallbackAudio.AacUpTo5Point1, "aac", 6, 384_000)]
    [InlineData(CmafFallbackAudio.AacStereo, "aac", 2, 128_000)]
    public void CreateAudioPlan_IneligibleSource_UsesConfiguredFallback(CmafFallbackAudio fallback, string codec, int channels, int bitRate)
    {
        // Arrange
        var audio = Source("mp2").Tracks[1] with { Channels = 8 };

        // Act
        var plan = CmafStreamPlanner.CreateAudioPlan(audio, CmafPreferredAudio.Source, fallback);

        // Assert
        Assert.False(plan.CopySource);
        Assert.Equal(codec, plan.Codec);
        Assert.Equal(channels, plan.Channels);
        Assert.Equal(bitRate, plan.BitRate);
        Assert.Equal(48_000, plan.SampleRate);
    }

    /// <summary>
    /// Verifies CMAF selection preserves Watch embedded-caption extraction metadata.
    /// </summary>
    [Fact]
    public void SelectTracks_EmbeddedCaptions_PreservesExtractorSelection()
    {
        // Arrange
        var source = new MediaProbeResult([], null);
        var request = new CmafStreamRequest
        {
            SubtitleTrack = 2,
            SubtitlePresentation = SubtitlePresentation.WebVtt,
            EmbeddedCaptions = true
        };

        // Act
        var selection = CmafStreamPlanner.SelectTracks(source, request, extractEmbeddedCaptions: true);

        // Assert
        Assert.True(selection.Subtitle?.IsEmbeddedClosedCaptions);
        Assert.Equal(SubtitlePresentation.WebVtt, selection.Subtitle?.SubtitlePresentation);
    }

    /// <summary>
    /// Verifies embedded captions are registered before standalone text subtitles in the player-facing track list.
    /// </summary>
    [Fact]
    public void GetSelectableSubtitles_EmbeddedCaptions_AreFirst()
    {
        // Arrange
        var source = new MediaProbeResult(
        [
            Track(0, MediaTrackType.Video, "h264"),
            Track(2, MediaTrackType.Subtitle, "subrip") with { SubtitlePresentation = SubtitlePresentation.WebVtt },
            Track(5, MediaTrackType.Subtitle, "eia_608") with
            {
                SubtitlePresentation = SubtitlePresentation.WebVtt,
                IsEmbeddedClosedCaptions = true
            },
            Track(3, MediaTrackType.Subtitle, "ass") with { SubtitlePresentation = SubtitlePresentation.WebVtt }
        ], null);

        // Act
        var subtitles = CmafStreamPlanner.GetSelectableSubtitles(source);

        // Assert
        Assert.Collection(
            subtitles,
            subtitle => Assert.Equal(5, subtitle.Index),
            subtitle => Assert.Equal(2, subtitle.Index),
            subtitle => Assert.Equal(3, subtitle.Index));
    }

    /// <summary>
    /// Verifies every text subtitle produces its own contained WebVTT artifact.
    /// </summary>
    [Fact]
    public void CreateArguments_TextSubtitles_ProducesAllWebVttSidecars()
    {
        // Arrange
        var source = new MediaProbeResult(
        [
            Track(0, MediaTrackType.Video, "h264"),
            Track(1, MediaTrackType.Audio, "aac"),
            Track(2, MediaTrackType.Subtitle, "subrip") with { SubtitlePresentation = SubtitlePresentation.WebVtt },
            Track(3, MediaTrackType.Subtitle, "ass") with { SubtitlePresentation = SubtitlePresentation.WebVtt }
        ], null);
        var selection = WebPlayerTrackPlanner.SelectTracks(source, 1, null);

        // Act
        var arguments = CmafStreamPlanner.CreateArguments(
            new VirtualTranscodeProfile(),
            source,
            selection,
            new CmafStreamRequest(),
            "manifest.mpd",
            new Dictionary<int, string> { [2] = "captions-2.vtt", [3] = "captions-3.vtt" });

        // Assert
        Assert.Equal(2, arguments.Count(argument => argument.StartsWith("captions-", StringComparison.Ordinal)));
        Assert.Contains("captions-2.vtt", arguments);
        Assert.Equal("captions-3.vtt", arguments[^1]);
    }

    private static MediaProbeResult Source(string audioCodec) =>
        new([Track(0, MediaTrackType.Video, "h264"), Track(1, MediaTrackType.Audio, audioCodec) with { Channels = 2 }], null);

    private static CmafCompatibilityProfile CreateAacOnlyCompatibilityProfile()
    {
        var results = CmafCompatibilityTestCatalog.All
            .Select(test => new CmafCapabilityResult
            {
                CaseId = test.Id,
                Kind = test.Kind,
                Request = test.Request,
                Status = test.IsUnavailable
                    ? CmafCapabilityStatus.Unavailable
                    : test.Kind == CmafCapabilityKind.Audio &&
                        test.Request.AudioCodec != CmafTestAudioCodec.Aac
                            ? CmafCapabilityStatus.Failed
                            : CmafCapabilityStatus.Passed
            })
            .ToArray();
        return new CmafCompatibilityProfile
        {
            BrowserIdentity = "aac-only-browser",
            CompletedAtUtc = DateTimeOffset.UtcNow,
            Claims = new CmafBrowserClaims { Aac = true },
            Results = results
        };
    }

    private static MediaTrackMetadata Track(int index, MediaTrackType type, string codec) =>
        new(index, type, codec, null, null, null, null, null);

    private static void AssertOption(IReadOnlyList<string> arguments, string option, string value)
    {
        var index = arguments.ToList().IndexOf(option);
        Assert.True(index >= 0, $"Expected option '{option}'.");
        Assert.True(index + 1 < arguments.Count);
        Assert.Equal(value, arguments[index + 1]);
    }

    private static void AssertOptionValue(IReadOnlyList<string> arguments, string option, string value)
    {
        Assert.Contains(
            arguments.Select((argument, index) => (argument, index)),
            item => item.argument == option && item.index + 1 < arguments.Count && arguments[item.index + 1] == value);
    }
}
