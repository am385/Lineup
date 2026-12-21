using Bunit;
using Lineup.App.Web.Components.Pages;
using Lineup.App.Web.Components.Streaming;
using Lineup.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies bitrate measurements and their provenance on playback and shared dashboard media surfaces.</summary>
public partial class WatchTests
{
    /// <summary>Verifies playback polls skip equal snapshots but render changed measured rates and guide listings.</summary>
    [Fact]
    public async Task StreamInformation_EqualSnapshots_SkipsPollsWithoutRateOrProgramChanges()
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var registry = new ActiveStreamRegistry();
        var guide = Substitute.For<ILineupGuideReader>();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        guide.GetVirtualChannelsAsync(Arg.Any<StreamingConfiguration>(), Arg.Any<VirtualDeviceId>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(
        [
            new GuideChannelSegment
            {
                GuideNumber = "42.1", GuideName = "Test Channel",
                Guide =
                [
                    new GuideCacheProgram { GuideNumber = "42.1", Title = "First Program", StartTime = now - 60, EndTime = now + 4 },
                    new GuideCacheProgram { GuideNumber = "42.1", Title = "Next Program", StartTime = now + 4, EndTime = now + 60 }
                ]
            }
        ]);
        await using var context = CreateContext(repository: guide, registry: registry);
        context.Services.AddSingleton<TimeProvider>(clock);
        ConfigureSuccessfulSession(context);
        var component = context.Render<Watch>(parameters => parameters.Add(page => page.ChannelNumber, "42.1"));
        var interval = TimeSpan.FromSeconds(1);
        await clock.WaitForTimerAsync(interval, Xunit.TestContext.Current.CancellationToken);
        component.WaitForAssertion(() => Assert.NotNull(component.Find("#cmafVideoPlayer")), timeout: LineupWebBunitContext.WaitTimeout);
        var stream = new ActiveStreamSnapshot("viewer", "42.1", HostedStreamFormat.Cmaf, clock.GetUtcNow().UtcDateTime, null,
            [new(MediaTrackType.Video, "h264", "copy", null, null, 1920, 1080, null, null, null)])
        {
            WorkerMediaSessionId = "session-1",
            VirtualOutput = new(null, []) { MeasuredRate = new(1_000_000, null, new Dictionary<int, long>()) }
        };
        registry.Register(stream);
        await component.InvokeAsync(() => clock.Advance(interval));
        var stableRenders = component.RenderCount;
        var initialRate = component.Find("[data-output-total-bitrate]").TextContent;
        var initialProgram = component.Find(".cmaf-now-playing").TextContent;

        // Act
        await component.InvokeAsync(() => clock.Advance(interval));
        var unchangedRenders = component.RenderCount;
        registry.Register(stream with { VirtualOutput = new(null, []) { MeasuredRate = new(2_000_000, null, new Dictionary<int, long>()) } });
        await component.InvokeAsync(() => clock.Advance(interval));
        var rateRenders = component.RenderCount;
        await component.InvokeAsync(() => clock.Advance(interval));

        // Assert
        Assert.Contains("1 Mbps (measured)", initialRate, StringComparison.Ordinal);
        Assert.Equal("First Program", initialProgram);
        Assert.Equal(stableRenders, unchangedRenders);
        Assert.True(rateRenders > stableRenders);
        Assert.True(component.RenderCount > rateRenders);
        Assert.Contains("2 Mbps (measured)", component.Find("[data-output-total-bitrate]").TextContent, StringComparison.Ordinal);
        Assert.Equal("Next Program", component.Find(".cmaf-now-playing").TextContent);
    }

    /// <summary>Verifies Watch uses live stage rates and does not render a packet-rate unit without a value.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StreamInformation_BitRates_PrefersMeasurementsAndHandlesUnavailable(bool measured, bool copyPhysicalEncoding)
    {
        // Arrange
        var physicalId = PhysicalDeviceId.New();
        var sourceId = new SourceChannelId(physicalId, "camera");
        var deviceState = Substitute.For<IPhysicalDeviceStatusService>();
        deviceState.Devices.Returns([CreateStreamSlotStatus(physicalId, new PhysicalReceiverStatus
        {
            Index = 0, SourceChannelId = sourceId, IsActive = true, IsStreaming = true
        })]);
        var registry = new ActiveStreamRegistry();
        await using var context = CreateContext(deviceState: deviceState, registry: registry);
        ConfigureSuccessfulSession(context);
        var component = context.Render<Watch>(parameters => parameters.Add(page => page.ChannelNumber, "42.1"));
        component.WaitForAssertion(() => Assert.NotNull(component.Find("#cmafVideoPlayer")), timeout: LineupWebBunitContext.WaitTimeout);
        var target = copyPhysicalEncoding ? 9_000_000 : 5_000_000;
        var raw = new ActiveStreamMediaSnapshot(null, []) { MeasuredRate = measured ? new(2_000_000, 1_300, new Dictionary<int, long>()) : null };
        var effective = raw with
        {
            MeasuredRate = measured ? new(1_500_000, 1_000, new Dictionary<int, long>()) : null,
            Tracks = [new(0, MediaTrackType.Video, "h264", 9_000_000, 1920, 1080, null, null)
                { MeasuredBitRate = measured ? 1_400_000 : null, BitRateIsTarget = copyPhysicalEncoding }]
        };
        var output = effective with
        {
            MeasuredRate = measured ? new(1_000_000, null, new Dictionary<int, long>()) : null,
            Tracks = [new(0, MediaTrackType.Video, "h264", target, 1920, 1080, null, null) { MeasuredBitRate = measured ? 900_000 : null, BitRateIsTarget = true }]
        };

        // Act
        registry.Register(new ActiveStreamSnapshot("camera-viewer", "42.1", HostedStreamFormat.Cmaf, DateTime.UtcNow, null,
            [new(MediaTrackType.Video, "h264", copyPhysicalEncoding ? "copy" : "h264", 9_000_000, target, 1920, 1080, null, null, null)])
        {
            WorkerMediaSessionId = "session-1",
            Flow = new() { PhysicalDeviceId = physicalId, SourceChannelId = sourceId },
            PhysicalInput = raw,
            PhysicalOutput = effective,
            VirtualOutput = output
        });
        await RefreshStreamInfoAsync(component);

        // Assert
        Assert.Equal(measured ? "2 Mbps (measured) · 1300 pps" : "N/A", component.Find("[data-receiver-rate]").TextContent.Trim());
        Assert.Contains(measured ? "1.5 Mbps (measured)" : "N/A", component.Find("[data-source-total-bitrate]").TextContent, StringComparison.Ordinal);
        Assert.Contains(measured ? "1 Mbps (measured)" : "N/A", component.Find("[data-output-total-bitrate]").TextContent, StringComparison.Ordinal);
        Assert.Contains(measured ? "1.4 Mbps (measured)" : copyPhysicalEncoding ? "9 Mbps (target)" : "9 Mbps (reported)", component.Markup, StringComparison.Ordinal);
        Assert.Contains(measured ? "900 kbps (measured)" : copyPhysicalEncoding ? "9 Mbps (target)" : "5 Mbps (target)", component.Markup, StringComparison.Ordinal);
        if (copyPhysicalEncoding)
        {
            Assert.DoesNotContain("9 Mbps (reported)", component.Markup, StringComparison.Ordinal);
        }
    }

    /// <summary>Verifies Dashboard's shared media component keeps measured, reported and target values distinct, including a real zero measurement.</summary>
    [Theory]
    [InlineData(null, "4 Mbps (reported)", "128 kbps (target)")]
    [InlineData(0L, "0 kbps (measured)", "0 kbps (measured)")]
    [InlineData(1_000_000L, "1 Mbps (measured)", "1 Mbps (measured)")]
    public async Task StreamMediaDetails_BitRates_UsesMeasuredPayloadAndContainerTotal(long? measured, string videoText, string audioText)
    {
        // Arrange
        await using var context = CreateContext();
        var media = new ActiveStreamMediaSnapshot(6_000_000,
        [
            new(0, MediaTrackType.Video, "h264", 4_000_000, 1920, 1080, null, null) { MeasuredBitRate = measured },
            new(1, MediaTrackType.Audio, "aac", 128_000, null, null, 2, 48_000) { MeasuredBitRate = measured, BitRateIsTarget = true }
        ])
        {
            MeasuredRate = measured.HasValue ? new(3_000_000, 2_000, new Dictionary<int, long>()) : null
        };

        // Act
        var component = context.Render<StreamMediaDetails>(parameters => parameters.Add(value => value.Media, media));

        // Assert
        Assert.Contains(videoText, component.Markup, StringComparison.Ordinal);
        Assert.Contains(audioText, component.Markup, StringComparison.Ordinal);
        Assert.Equal(measured.HasValue ? "Total: 3 Mbps (measured)" : "Total: 6 Mbps (reported)", component.Find("[data-stream-total-bitrate]").TextContent);
    }
}
