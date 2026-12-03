using Lineup.Core.Common.Streaming;
using Lineup.Plugin.WebPlayer.FFmpeg;
using Xunit;

namespace Lineup.Plugin.WebPlayer.Tests;

/// <summary>Verifies active-stream media snapshots across processing stages.</summary>
public sealed class ActiveStreamPlanFactoryTests
{
    /// <summary>Verifies retained stage inventories distinguish incomplete audio discovery from a declared video-only source.</summary>
    [Theory]
    [InlineData(AudioDiscoveryStatus.Unknown)]
    [InlineData(AudioDiscoveryStatus.DeclaredAbsent)]
    [InlineData(AudioDiscoveryStatus.ExpectedMissing)]
    public void CreateMpegTs_VideoOnly_RetainsAudioDiscoveryStatus(AudioDiscoveryStatus discovery)
    {
        // Arrange
        var source = new MediaProbeResult([new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1280, 720, null, null)], null) { AudioDiscovery = discovery };

        // Act
        var snapshot = ActiveStreamPlanFactory.CreateMpegTs("session", "140.1", DateTime.UtcNow, source, new VirtualTranscodeProfile());

        // Assert
        Assert.Equal(discovery, snapshot.PhysicalInput!.AudioDiscovery);
        Assert.Equal(discovery, snapshot.PhysicalOutput!.AudioDiscovery);
        Assert.Equal(discovery, snapshot.VirtualOutput!.AudioDiscovery);
    }

    /// <summary>Verifies MPEG-TS planning retains raw, effective, and final media independently.</summary>
    [Fact]
    public void CreateMpegTs_ProcessedSource_RetainsEveryMediaBoundary()
    {
        // Arrange
        var rawSource = Source("mpeg2video", "ac3");
        var effectiveSource = Source("hevc", "ac3");
        var profile = new VirtualTranscodeProfile { ConvertHevcToH264 = true };

        // Act
        var snapshot = ActiveStreamPlanFactory.CreateMpegTs("session", "7.1", DateTime.UtcNow, rawSource, effectiveSource, profile);

        // Assert
        Assert.Equal("mpeg2video", Assert.Single(snapshot.PhysicalInput!.Tracks, track => track.Type == MediaTrackType.Video).Codec);
        Assert.Equal("hevc", Assert.Single(snapshot.PhysicalOutput!.Tracks, track => track.Type == MediaTrackType.Video).Codec);
        Assert.Equal("h264", Assert.Single(snapshot.VirtualOutput!.Tracks, track => track.Type == MediaTrackType.Video).Codec);
        Assert.Equal("ac3", Assert.Single(snapshot.VirtualOutput.Tracks, track => track.Type == MediaTrackType.Audio).Codec);
        Assert.Equal(AudioDiscoveryStatus.Detected, snapshot.PhysicalInput.AudioDiscovery);
        Assert.Equal(AudioDiscoveryStatus.Detected, snapshot.PhysicalOutput.AudioDiscovery);
        Assert.Equal(AudioDiscoveryStatus.Detected, snapshot.VirtualOutput.AudioDiscovery);
    }

    /// <summary>Verifies generated slates expose complete media at every stage.</summary>
    [Fact]
    public void CreateProtectedSlate_SyntheticMedia_PopulatesEveryBoundary()
    {
        // Arrange
        var startedAtUtc = DateTime.UtcNow;

        // Act
        var snapshot = ActiveStreamPlanFactory.CreateProtectedSlate("session", "7.1", HostedStreamFormat.Cmaf, startedAtUtc);

        // Assert
        Assert.Equal(["h264", "aac"], snapshot.PhysicalInput!.Tracks.Select(track => track.Codec));
        Assert.Equal(["h264", "aac"], snapshot.PhysicalOutput!.Tracks.Select(track => track.Codec));
        Assert.Equal(["h264", "aac"], snapshot.VirtualOutput!.Tracks.Select(track => track.Codec));
    }

    /// <summary>Verifies an unknown copied-video bitrate does not produce a misleading audio-only total.</summary>
    [Fact]
    public void CreateMpegTs_CopyWithUnknownVideoBitRate_LeavesOutputTotalUnknown()
    {
        // Arrange
        var source = new MediaProbeResult(
            [
                new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1920, 1080, null, null),
                new MediaTrackMetadata(1, MediaTrackType.Audio, "ac3", 192_000, null, null, 2, 48_000)
            ],
            null);

        // Act
        var snapshot = ActiveStreamPlanFactory.CreateMpegTs("session", "7.1", DateTime.UtcNow, source, new VirtualTranscodeProfile());

        // Assert
        Assert.Null(snapshot.VirtualOutput!.BitRate);
    }

    /// <summary>Verifies encoded targets do not manufacture a measured container total during warm-up.</summary>
    [Fact]
    public void CreateMpegTs_EncodedOutput_SeparatesTargetsFromReportedInput()
    {
        // Arrange
        var source = Source("h264", "aac");

        // Act
        var snapshot = ActiveStreamPlanFactory.CreateMpegTs("session", "7.1", DateTime.UtcNow, source,
            new VirtualTranscodeProfile { AlwaysTranscodeVideo = true, MaximumVideoBitRateMbps = 3 });

        // Assert
        Assert.Equal(4_000_000, snapshot.PhysicalInput!.BitRate);
        Assert.Null(snapshot.PhysicalInput.Tracks[0].BitRateStreamId);
        Assert.Null(snapshot.VirtualOutput!.BitRate);
        var encoded = Assert.Single(snapshot.VirtualOutput.Tracks, track => track.Type == MediaTrackType.Video);
        Assert.Equal(3_000_000, encoded.BitRate);
        Assert.True(encoded.BitRateIsTarget);
        Assert.Equal(0x100, encoded.BitRateStreamId);
    }

    /// <summary>Verifies copying physical encoder output retains target provenance and maps its generated transport PID.</summary>
    [Fact]
    public void CreateMpegTs_CopyOfPhysicalEncoding_RetainsTargetProvenance()
    {
        // Arrange
        var raw = Source("hevc", "aac");
        var effective = raw with
        {
            BitRate = null,
            Tracks = [raw.Tracks[0] with { Codec = "h264", BitRateIsTarget = true }, raw.Tracks[1]]
        };

        // Act
        var snapshot = ActiveStreamPlanFactory.CreateMpegTs("session", "7.1", DateTime.UtcNow, raw, effective, new VirtualTranscodeProfile());

        // Assert
        Assert.Equal(0x100, snapshot.PhysicalOutput!.Tracks[0].BitRateStreamId);
        Assert.True(snapshot.PhysicalOutput.Tracks[0].BitRateIsTarget);
        Assert.True(snapshot.VirtualOutput!.Tracks[0].BitRateIsTarget);
        Assert.Equal("copy", snapshot.Tracks[0].OutputCodec);
        Assert.Null(snapshot.VirtualOutput.BitRate);
    }

    private static MediaProbeResult Source(string videoCodec, string audioCodec) =>
        new(
            [
                new MediaTrackMetadata(0, MediaTrackType.Video, videoCodec, 3_500_000, 1920, 1080, null, null),
                new MediaTrackMetadata(1, MediaTrackType.Audio, audioCodec, 192_000, null, null, 6, 48_000)
            ],
            4_000_000);
}
