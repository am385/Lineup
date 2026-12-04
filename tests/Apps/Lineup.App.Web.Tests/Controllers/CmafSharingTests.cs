using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Lineup.App.Web.Controllers;
using Lineup.App.Web.Services.Playback;
using Lineup.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.Extensions;
using Xunit;

namespace Lineup.App.Web.Tests.Controllers;

/// <summary>Verifies typed management playback and its HTTP adapter with real coordinator lifetimes, storage, and encoder processes.</summary>
public sealed class CmafSharingTests
{
    /// <summary>Verifies a stalled or evicted reduced attempt is replaced on the same acquisition without publishing partial output.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Service_FailedReducedDiscovery_ReleasesAttemptAndStartsStandardDiscovery(bool evictBuffer)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var graphClock = new ControlledTimeProvider();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(graphClock).AddEpgCore().BuildServiceProvider();
        var graph = services.GetRequiredService<IStreamingSessionGraph>();
        var pipe = new System.IO.Pipelines.Pipe();
        await using var fixture = new Fixture { HoldReadiness = true };
        var source = new MediaProbeResult(
        [
            new MediaTrackMetadata(0, MediaTrackType.Video, "hevc", null, 1280, 720, null, null)
                { TransportStreamId = 0x31, ScanType = VideoScanType.Progressive, Profile = "Main 10", Level = 123 },
            new MediaTrackMetadata(1, MediaTrackType.Audio, "ac4", null, null, null, 2, 48_000) { TransportStreamId = 0x32 }
        ], null);
        fixture.UseBufferedSource(graph, pipe, source);
        if (evictBuffer)
        {
            fixture.BeforeEncoderStarts = request =>
            {
                if (request.Arguments.Contains("512000"))
                {
                    File.WriteAllBytes(Path.Combine(request.WorkingDirectory!, "chunk-0-00009.m4s"), [1]);
                    graphClock.Advance(TimeSpan.FromSeconds(36));
                }
            };
        }
        var started = fixture.BeginServiceStart("viewer", new() { PreferredVideo = CmafPreferredVideo.Source, PreferredAudio = CmafPreferredAudio.Fallback });
        try
        {
            await fixture.EncoderStarted.WaitAsync(BunitContext.WaitTimeout, token);
            await fixture.StartupClock.WaitForTimerAsync(TimeSpan.FromSeconds(6), token);
            var first = fixture.EncoderRequests[0];
            Assert.Contains("512000", first.Arguments);
            var staleFragment = Path.Combine(first.WorkingDirectory!, "chunk-0-00009.m4s");
            if (!evictBuffer)
            {
                Assert.True(fixture.IsEncoderRunning);
                File.WriteAllBytes(staleFragment, [1]);
            }

            // Act
            if (!evictBuffer)
            {
                fixture.StartupClock.Advance(TimeSpan.FromSeconds(6));
            }
            await fixture.SecondEncoderStarted.WaitAsync(BunitContext.WaitTimeout, token);
            fixture.PublishReadiness();
            var result = await started.Start.WaitAsync(BunitContext.WaitTimeout, token);

            // Assert
            Assert.NotNull(result.Presentation);
            Assert.Equal(2, fixture.EncoderCount);
            Assert.Contains("2000000", fixture.EncoderRequests[1].Arguments);
            Assert.True(fixture.FirstEncoderExited);
            Assert.False(File.Exists(staleFragment));
            Assert.Equal(evictBuffer ? 1 : 0, graph.GetDiagnostics().BufferEvictions);
            await fixture.PhysicalRuntime.Received(1).OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await started.Service.DisposeAsync();
            await graph.StopAsync(CancellationToken.None);
            await pipe.Writer.CompleteAsync();
        }
    }

    /// <summary>Verifies unavailable hardware uses software only with explicit permission and retains requested/actual encoder diagnostics for shared viewers.</summary>
    /// <param name="fallback">Whether software fallback is allowed.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_UnavailableHardware_RequiresExplicitSoftwareFallback(bool fallback)
    {
        // Arrange
        await using var fixture = new Fixture { HardwareUnavailable = true, Admission = new(new() { MaximumProcessingOperations = 1 }) };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Nvenc, AllowSoftwareFallback = fallback } }
        };
        var request = new CmafStreamRequest { Quality = WebPlayerQuality.Medium };
        var first = fixture.BeginServiceStart("first", request);

        // Act
        var result = await first.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.Single(fixture.HardwareProbeExits);
        await Task.WhenAll(fixture.HardwareProbeExits).WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        if (fallback)
        {
            var presentation = Assert.IsType<ManagementPlaybackPresentation>(result.Presentation);
            var second = fixture.BeginServiceStart("second", request);
            var joined = Assert.IsType<ManagementPlaybackPresentation>((await second.Start).Presentation);
            Assert.Equal(1, fixture.EncoderCount);
            Assert.Contains("libx264", Assert.Single(fixture.EncoderRequests).Arguments);
            Assert.All(fixture.ActiveStreams.GetActiveStreams(), stream =>
            {
                Assert.Equal(HardwareVideoEncoder.Nvenc, stream.RequestedVideoEncoder);
                Assert.Equal("libx264", stream.ActiveVideoEncoder);
                Assert.True(stream.HardwareFallbackApplied);
            });
            Assert.True(first.Service.Stop(presentation.SessionId));
            Assert.True(second.Service.Stop(joined.SessionId));
        }
        else
        {
            Assert.Null(result.Presentation);
            var failure = Assert.IsType<ManagementPlaybackFailure>(result.Failure);
            Assert.Equal(ManagementPlaybackFailureKind.MediaFailure, failure.Kind);
            Assert.Equal("encoder", failure.Stage);
            Assert.Equal(0, fixture.EncoderCount);
        }
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasPresentationWorkspace &&
            fixture.Admission.GetDiagnostics().Processing == 0);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies the processing subscriber can join the selected physical acquisition without reopening it.</summary>
    [Fact]
    public async Task Service_ColdStart_KeepsSelectedSourceUntilProcessingSubscribes()
    {
        // Arrange
        await using var fixture = new Fixture();

        // Act
        var result = await fixture.BeginServiceStart("viewer").Start;

        // Assert
        Assert.NotNull(result.Presentation);
        Assert.True(fixture.FirstInputJoinedReservedSource);
        Assert.Equal(0, fixture.ActiveSelections);
        Assert.Equal(1, fixture.ActiveInputs);
    }

    /// <summary>Verifies a successful probe followed by real encoder initialization failure gets at most one allowed software retry after owned cleanup.</summary>
    /// <param name="fallback">Whether software fallback is allowed.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_HardwareInitializationFails_RetriesOnlyWhenAllowed(bool fallback)
    {
        // Arrange
        await using var fixture = new Fixture { FailHardwareInitialization = true, Admission = new(new() { MaximumProcessingOperations = 1 }) };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Nvenc, AllowSoftwareFallback = fallback } }
        };
        var started = fixture.BeginServiceStart("viewer", new CmafStreamRequest { Quality = WebPlayerQuality.Medium });

        // Act
        var result = await started.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, fixture.HardwareProbeExits.Count);
        await Task.WhenAll(fixture.HardwareProbeExits).WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(fallback ? 2 : 1, fixture.EncoderCount);
        Assert.Contains("h264_nvenc", fixture.EncoderRequests[0].Arguments);
        if (fallback)
        {
            var presentation = Assert.IsType<ManagementPlaybackPresentation>(result.Presentation);
            Assert.Contains("libx264", fixture.EncoderRequests[1].Arguments);
            Assert.False(fixture.HadStaleFilesAtFallbackStart);
            Assert.True(Assert.Single(fixture.ActiveStreams.GetActiveStreams()).HardwareFallbackApplied);
            Assert.True(started.Service.Stop(presentation.SessionId));
        }
        else
        {
            Assert.Null(result.Presentation);
            Assert.Equal(ManagementPlaybackFailureKind.MediaFailure, Assert.IsType<ManagementPlaybackFailure>(result.Failure).Kind);
        }
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasPresentationWorkspace &&
            fixture.Admission.GetDiagnostics().Processing == 0);
        Assert.Empty(fixture.Outputs.GetViewers());
    }

    /// <summary>Verifies canceling a pending hardware probe releases the probe, admission and workspace without starting fallback playback.</summary>
    [Fact]
    public async Task Service_HardwareProbeCanceled_ReleasesOwnedResourcesWithoutFallback()
    {
        // Arrange
        await using var fixture = new Fixture { HoldHardwareProbe = true, Admission = new(new() { MaximumProcessingOperations = 1 }) };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Nvenc, AllowSoftwareFallback = true } }
        };
        var started = fixture.BeginServiceStart("viewer", new CmafStreamRequest { Quality = WebPlayerQuality.Medium });
        await fixture.HardwareProbeStarted.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(fixture.HardwareProbeExits).IsCompleted);

        // Act
        await started.Cancellation.CancelAsync();
        var result = await started.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsCanceled);
        await Task.WhenAll(fixture.HardwareProbeExits).WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.HasPresentationWorkspace &&
            fixture.Admission.GetDiagnostics().Processing == 0);
        Assert.Equal(0, fixture.EncoderCount);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies fallback permission does not mask unrelated failures or retain a disposed processor when replacement launch fails.</summary>
    /// <param name="failure">The controlled failure before or during replacement startup.</param>
    /// <param name="code">The expected explicit failure code.</param>
    [Theory]
    [InlineData("process", "media_process_failed")]
    [InlineData("input", "media_source_failed")]
    [InlineData("replacement", "media_process_failed")]
    public async Task Service_HardwareFallbackPermission_PreservesOtherFailuresAndCleanup(string failure, string code)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            HoldReadiness = true,
            ProcessFailure = failure == "process" ? new MediaProcessException("PRIVATE process failure") : null,
            InputFailure = failure == "input" ? new IOException("PRIVATE source failure") : null,
            FailHardwareInitialization = failure == "replacement",
            FallbackProcessFailure = failure == "replacement" ? new MediaProcessException("PRIVATE replacement failure") : null,
            Admission = new(new() { MaximumProcessingOperations = 1 })
        };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Nvenc, AllowSoftwareFallback = true } }
        };
        var started = fixture.BeginServiceStart("viewer", new CmafStreamRequest { Quality = WebPlayerQuality.Medium });

        // Act
        var result = await started.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(result.Presentation);
        var error = Assert.IsType<ManagementPlaybackFailure>(result.Failure);
        Assert.Equal(ManagementPlaybackFailureKind.MediaFailure, error.Kind);
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain("PRIVATE", error.Error, StringComparison.Ordinal);
        Assert.Equal(failure == "process" ? 0 : 1, fixture.EncoderCount);
        Assert.All(fixture.EncoderRequests, request => Assert.Contains("h264_nvenc", request.Arguments));
        Assert.Equal(2, fixture.HardwareProbeExits.Count);
        await Task.WhenAll(fixture.HardwareProbeExits).WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasPresentationWorkspace &&
            fixture.Admission.GetDiagnostics().Processing == 0);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Equivalent Auto and manual browser policies share one GPU producer while retaining independent viewer diagnostics and lifetimes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Service_EquivalentResolvedPolicies_ShareOneEncoder(bool joinPending)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Nvenc } }
        };
        fixture.ProbeOverride = new MediaProbeResult(
        [
            new MediaTrackMetadata(0, MediaTrackType.Video, "mpeg2video", null, 704, 480, null, null),
            new MediaTrackMetadata(1, MediaTrackType.Audio, "ac3", 192_000, null, null, 2, 48_000) { Language = "eng" }
        ], null);
        var automatic = new CmafStreamRequest
        {
            CompatibilityProfile = new()
            {
                BrowserIdentity = "automatic-browser",
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Claims = new() { Aac = true },
                Results = CmafCompatibilityTestCatalog.All.Select(test => new CmafCapabilityResult
                {
                    CaseId = test.Id,
                    Kind = test.Kind,
                    Request = test.Request,
                    Status = test.IsUnavailable ? CmafCapabilityStatus.Unavailable :
                        test.Kind == CmafCapabilityKind.Audio && test.Request.AudioCodec != CmafTestAudioCodec.Aac ? CmafCapabilityStatus.Failed : CmafCapabilityStatus.Passed
                }).ToArray()
            },
            Overrides = new() { Enabled = true, Quality = WebPlayerQuality.High, FallbackAudio = CmafFallbackAudio.AacStereo, Protocol = CmafPlaybackProtocol.Hls }
        };
        var manual = automatic with
        {
            CompatibilityProfile = automatic.CompatibilityProfile with { BrowserIdentity = "manual-browser", CompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1) },
            Overrides = automatic.Overrides with { Audio = CmafPreferredAudio.Fallback, Video = CmafPreferredVideo.Source, Protocol = CmafPlaybackProtocol.Dash }
        };
        var first = fixture.BeginServiceStart("automatic", automatic);
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        if (!joinPending)
        {
            fixture.PublishReadiness();
            await first.Start;
        }
        var second = fixture.BeginServiceStart("manual", manual);
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);
        fixture.PublishReadiness();
        var presentations = (await Task.WhenAll(first.Start, second.Start)).Select(result => Assert.IsType<ManagementPlaybackPresentation>(result.Presentation)).ToArray();

        // Assert
        Assert.NotEqual(presentations[0].SessionId, presentations[1].SessionId);
        Assert.Equal(1, fixture.EncoderCount);
        Assert.Equal(1, fixture.Outputs.ActiveOutputCount);
        Assert.Equal(1, fixture.ActiveInputs);
        Assert.Contains("h264_nvenc", Assert.Single(fixture.EncoderRequests).Arguments);
        var streams = fixture.ActiveStreams.GetActiveStreams();
        Assert.Equal(2, streams.Count);
        Assert.All(streams, stream => Assert.Equal("h264_nvenc", stream.ActiveVideoEncoder));
        Assert.Contains("Auto", Assert.Single(streams.Single(stream => stream.ClientId == "automatic").VirtualOutput!.Tracks, track => track.Type == MediaTrackType.Audio).RenditionTitle!, StringComparison.Ordinal);
        Assert.Contains("Override", Assert.Single(streams.Single(stream => stream.ClientId == "manual").VirtualOutput!.Tracks, track => track.Type == MediaTrackType.Audio).RenditionTitle!, StringComparison.Ordinal);
        Assert.True(first.Service.Stop(presentations[0].SessionId));
        Assert.True(second.Service.GetPlaybackStatus(presentations[1].SessionId).IsActive);
        Assert.True(fixture.IsEncoderRunning);
        Assert.True(second.Service.Stop(presentations[1].SessionId));
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning);
    }

    /// <summary>Verifies local Watch viewers report the launched encoder, including viewers joining pending or ready producers.</summary>
    [Theory]
    [InlineData(HardwareVideoEncoder.Nvenc, WebPlayerQuality.Medium, "h264_nvenc", false)]
    [InlineData(HardwareVideoEncoder.Nvenc, WebPlayerQuality.Medium, "h264_nvenc", true)]
    [InlineData(HardwareVideoEncoder.Software, WebPlayerQuality.Medium, "libx264", false)]
    [InlineData(HardwareVideoEncoder.Software, WebPlayerQuality.Medium, "libx264", true)]
    [InlineData(HardwareVideoEncoder.Nvenc, WebPlayerQuality.AppDefault, "copy", false)]
    [InlineData(HardwareVideoEncoder.Nvenc, WebPlayerQuality.AppDefault, "copy", true)]
    public async Task Service_ReadyViewers_ReportActualEncoder(HardwareVideoEncoder encoder, WebPlayerQuality quality, string actualEncoder, bool joinPending)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { HardwareEncoding = new() { Encoder = encoder } }
        };
        var request = new CmafStreamRequest { Quality = quality };
        var first = fixture.BeginServiceStart("first", request);
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(fixture.ActiveStreams.GetActiveStreams()).ActiveVideoEncoder);

        // Act
        Task<ManagementPlaybackStartResult> second;
        if (joinPending)
        {
            second = fixture.BeginServiceStart("second", request).Start;
            await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);
            fixture.PublishReadiness();
        }
        else
        {
            fixture.PublishReadiness();
            await first.Start;
            second = fixture.BeginServiceStart("second", request).Start;
        }
        var results = await Task.WhenAll(first.Start, second);

        // Assert
        Assert.All(results, result => Assert.NotNull(result.Presentation));
        var arguments = Assert.Single(fixture.EncoderRequests).Arguments;
        Assert.Equal(actualEncoder, arguments[Array.IndexOf(arguments.ToArray(), "-c:v:0") + 1]);
        if (actualEncoder == "copy")
        {
            Assert.Empty(fixture.HardwareProbeExits);
        }
        var streams = fixture.ActiveStreams.GetActiveStreams();
        Assert.Equal(2, streams.Count);
        Assert.Equal(["first", "second"], streams.Select(stream => stream.ClientId).Order());
        Assert.All(streams, stream =>
        {
            Assert.Equal(encoder, stream.RequestedVideoEncoder);
            Assert.Equal(actualEncoder, stream.ActiveVideoEncoder);
            Assert.False(stream.HardwareFallbackApplied);
            Assert.Equal("effective-producer", stream.Flow!.ProducerNodeId);
        });
    }

    /// <summary>Real input EOF/failure reaches passive viewer status without reviving an explicitly stopped peer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Service_EstablishedSourceLoss_ClassifiesSurvivingViewer(bool failed)
    {
        // Arrange
        await using var fixture = new Fixture();
        var first = fixture.BeginServiceStart("stopped");
        var stopped = Assert.IsType<ManagementPlaybackPresentation>((await first.Start).Presentation);
        var second = fixture.BeginServiceStart("survivor");
        var survivor = Assert.IsType<ManagementPlaybackPresentation>((await second.Start).Presentation);
        Assert.True(first.Service.Stop(stopped.SessionId));

        // Act
        fixture.EndSource(failed ? new IOException("Synthetic source read failure.") : null);
        await WaitUntilAsync(() => !second.Service.GetPlaybackStatus(survivor.SessionId).IsActive);
        var status = second.Service.GetPlaybackStatus(survivor.SessionId);

        // Assert
        Assert.True(status.Retryable);
        Assert.Equal(failed ? "source_failure" : "source_eof", status.Code);
        Assert.False(first.Service.GetPlaybackStatus(stopped.SessionId).Retryable);
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning);
    }

    /// <summary>Verifies producer cleanup cannot block later process-exit callbacks needed by its owned media tasks.</summary>
    [Fact]
    public async Task Service_ProcessExitCleanup_DoesNotBlockLaterExitCallbacks()
    {
        // Arrange
        await using var fixture = new Fixture();
        var started = fixture.BeginServiceStart("viewer");
        var presentation = Assert.IsType<ManagementPlaybackPresentation>((await started.Start).Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(Assert.Single(fixture.Outputs.GetViewers()).State);
        var session = Assert.IsType<ManagementPlaybackService.CmafSession>(producer.Session);
        var exitCallbackCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.Tasks.Track(exitCallbackCompleted.Task, NullLogger.Instance, "later process-exit callback");
        session.Process!.Exited += (_, _) => exitCallbackCompleted.TrySetResult();
        var processId = session.Process.Id;
        var cancellation = producer.Tasks.CreateCancellation(TestContext.Current.CancellationToken);
        var processAssociation = ReadProcessIdAfterCancellationAsync();
        producer.Tasks.Track(processAssociation, fixture.Logger, "process association");

        async Task<int> ReadProcessIdAfterCancellationAsync()
        {
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellation.Token.Register(() => canceled.TrySetResult());
            await canceled.Task;
            return session.Process.Id;
        }

        // Act
        try
        {
            await fixture.TerminateEncoderAsync();
            await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Assert
            Assert.True(exitCallbackCompleted.Task.IsCompletedSuccessfully);
            Assert.Equal(processId, await processAssociation);
            Assert.False(started.Service.GetPlaybackStatus(presentation.SessionId).IsActive);
            Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
            Assert.Equal(0, fixture.ActiveInputs);
            Assert.False(fixture.HasEncoderDirectory);
        }
        finally
        {
            exitCallbackCompleted.TrySetResult();
            await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Unexpected published exits retain drained stderr and exit status at Warning, including a clean but unrequested exit.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(234)]
    public async Task Service_PublishedProcessorExits_LogsDrainedBoundedDiagnostics(int exitCode)
    {
        // Arrange
        await using var fixture = new Fixture { EncoderExitCode = exitCode };
        var started = fixture.BeginServiceStart("diagnostics");
        var presentation = Assert.IsType<ManagementPlaybackPresentation>((await started.Start).Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(Assert.Single(fixture.Outputs.GetViewers()).State);

        // Act
        fixture.EndSource(null);
        await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        var values = Assert.Single(fixture.Logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == "Log" && Equals(call.GetArguments()[0], LogLevel.Warning))
            .Select(call => Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(call.GetArguments()[2]).ToDictionary(pair => pair.Key, pair => pair.Value)),
            state => state.ContainsKey("ProcessExitCode"));
        Assert.Equal(presentation.SessionId, values["MediaSessionId"]);
        Assert.Equal(exitCode, values["ProcessExitCode"]);
        Assert.Equal("source_eof", values["SourceTerminationCode"]);
        var diagnostics = Assert.IsType<string>(values["DiagnosticTail"]);
        Assert.InRange(diagnostics.Length, 1, 16_384);
        Assert.InRange(diagnostics.Split('\n').Length, 1, 50);
        Assert.EndsWith("final-error", diagnostics, StringComparison.Ordinal);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.HasEncoderDirectory);
    }

    /// <summary>Explicit viewer stop never reports the intentionally terminated encoder as an unexpected playback exit.</summary>
    [Fact]
    public async Task Service_ExplicitStop_DoesNotLogUnexpectedProcessorExit()
    {
        // Arrange
        await using var fixture = new Fixture();
        var started = fixture.BeginServiceStart("stopping");
        var presentation = Assert.IsType<ManagementPlaybackPresentation>((await started.Start).Presentation);

        // Act
        Assert.True(started.Service.Stop(presentation.SessionId));

        // Assert
        Assert.DoesNotContain(fixture.Logger.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == "Log" &&
            Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(call.GetArguments()[2]).Any(pair => pair.Key == "ProcessExitCode"));
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.IsEncoderRunning);
    }

    /// <summary>A failed diagnostic monitor or exit-log provider cannot strand an exited producer's input, viewer, or artifacts.</summary>
    [Theory]
    [InlineData(LogLevel.Debug)]
    [InlineData(LogLevel.Warning)]
    public async Task Service_ExitDiagnosticsFail_StillReleasesProducer(LogLevel failureLevel)
    {
        // Arrange
        await using var fixture = new Fixture { EncoderExitCode = 234 };
        var logger = new FailingDiagnosticLogger(fixture.Logger, failureLevel);
        fixture.Logger = logger;
        var started = fixture.BeginServiceStart("failed-diagnostics");
        var presentation = Assert.IsType<ManagementPlaybackPresentation>((await started.Start).Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(Assert.Single(fixture.Outputs.GetViewers()).State);
        if (failureLevel == LogLevel.Debug)
        {
            await logger.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // Act
        await fixture.TerminateEncoderAsync();
        await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(logger.Failed.Task.IsCompletedSuccessfully);
        Assert.False(started.Service.GetPlaybackStatus(presentation.SessionId).IsActive);
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.HasEncoderDirectory);
    }

    /// <summary>Synthetic presentations also include their immutable quality/media plan in sharing identity.</summary>
    [Fact]
    public async Task Service_ProtectedSlates_DifferentPlansDoNotShare()
    {
        // Arrange
        await using var fixture = new Fixture { ProtectedContent = true };
        fixture.Settings.ProtectedContentMode = ProtectedContentMode.StreamSlate;
        var first = fixture.BeginServiceStart("first");
        await first.Start;

        // Act
        var second = fixture.BeginServiceStart("second", new CmafStreamRequest { Quality = WebPlayerQuality.Low });
        var result = await second.Start;

        // Assert
        Assert.NotNull(result.Presentation);
        Assert.Equal(2, fixture.EncoderCount);
        Assert.Equal(2, fixture.Outputs.ActiveOutputCount);
    }

    /// <summary>A pending or warm output from a replaced adapter generation must not accept viewers for the new runtime.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_RuntimeReplacement_DoesNotJoinPendingOrWarmProducer(bool pending)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = pending };
        fixture.Settings.Streaming = fixture.Settings.Streaming with { KeepWarmPeriodSeconds = 60 };
        var first = fixture.BeginServiceStart("old-generation");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        if (!pending)
        {
            var old = Assert.IsType<ManagementPlaybackPresentation>((await first.Start).Presentation);
            first.Service.Stop(old.SessionId);
        }

        // Act
        fixture.PhysicalRuntime = Substitute.For<IPhysicalTunerDevice>();
        var second = fixture.BeginServiceStart("new-generation");
        await Task.WhenAny(fixture.SecondEncoderStarted, second.Start).WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        if (!fixture.SecondEncoderStarted.IsCompletedSuccessfully)
        {
            var early = await second.Start;
            Assert.Fail($"The replacement runtime did not start its own encoder: {early.Failure}");
        }
        fixture.PublishReadiness();
        var result = await second.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        await first.Start;

        // Assert
        Assert.NotNull(result.Presentation);
        Assert.Equal(2, fixture.EncoderCount);
        Assert.Equal(2, fixture.Outputs.ActiveOutputCount);
    }

    /// <summary>Verifies typed application startup shares producers and independently owns viewers without constructing an MVC controller.</summary>
    [Fact]
    public async Task Service_EquivalentViewers_ShareProducerAndStopIndependently()
    {
        // Arrange
        await using var fixture = new Fixture();
        var first = fixture.BeginServiceStart("first");
        var firstResult = await first.Start;
        var firstPresentation = Assert.IsType<ManagementPlaybackPresentation>(firstResult.Presentation);
        var second = fixture.BeginServiceStart("second");
        var secondPresentation = Assert.IsType<ManagementPlaybackPresentation>((await second.Start).Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(fixture.Outputs.GetViewers().First().State);

        // Act
        first.Cancellation.Cancel();
        Assert.True(first.Service.Stop(firstPresentation.SessionId));

        // Assert
        Assert.Same(first.Service, second.Service);
        Assert.Equal(1, fixture.EncoderCount);
        Assert.NotEqual(firstPresentation.SessionId, secondPresentation.SessionId);
        Assert.False(first.Service.TryGetArtifacts(firstPresentation.SessionId, out _));
        Assert.True(second.Service.TryGetArtifacts(secondPresentation.SessionId, out _));
        Assert.Single(second.Service.GetViewers());
        Assert.True(fixture.IsEncoderRunning);
        Assert.False(producer.LifetimeToken.IsCancellationRequested);

        // Act
        Assert.True(second.Service.Stop(secondPresentation.SessionId));
        await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(producer.StartupCompletion.IsCompletedSuccessfully);
        Assert.False(fixture.IsEncoderRunning);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.HasEncoderDirectory);
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies application readiness survives the initiating viewer's cancellation or explicit stop without an HTTP request.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_InitiatorLeavesBeforeReadiness_SurvivorReceivesPresentation(bool cancel)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var first = fixture.BeginServiceStart("owner");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = fixture.BeginServiceStart("survivor");
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(fixture.Outputs.GetViewers().First().State);

        // Act
        if (cancel)
        {
            first.Cancellation.Cancel();
        }
        else
        {
            Assert.Equal(1, fixture.ActiveStreams.RequestStopByClientId("owner"));
        }
        var departed = await first.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fixture.PublishReadiness();
        var surviving = await second.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(departed.IsCanceled);
        Assert.NotNull(surviving.Presentation);
        Assert.False(producer.LifetimeToken.IsCancellationRequested);
        Assert.Equal("survivor", Assert.Single(fixture.ActiveStreams.GetActiveStreams()).ClientId);
        Assert.Single(second.Service.GetViewers());
        Assert.Equal(1, fixture.EncoderCount);
        Assert.True(second.Service.Stop(surviving.Presentation.SessionId));
        Assert.True(producer.Stopped.IsCompletedSuccessfully);
        Assert.Equal(0, fixture.ActiveInputs);
    }

    /// <summary>Verifies application-owned inactivity expiry preserves a renewed viewer and releases every task after the final expiry.</summary>
    [Fact]
    public async Task Service_InactivityExpiry_ReleasesOnlyExpiredViewerThenProducer()
    {
        // Arrange
        await using var fixture = new Fixture();
        var first = fixture.BeginServiceStart("idle");
        var firstPresentation = Assert.IsType<ManagementPlaybackPresentation>((await first.Start).Presentation);
        var second = fixture.BeginServiceStart("active");
        var secondPresentation = Assert.IsType<ManagementPlaybackPresentation>((await second.Start).Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(fixture.Outputs.GetViewers().First().State);

        // Act
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.True(second.Service.TryGetArtifacts(secondPresentation.SessionId, out _));
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 1);

        // Assert
        Assert.False(first.Service.TryGetArtifacts(firstPresentation.SessionId, out _));
        Assert.Equal(secondPresentation.SessionId, Assert.Single(second.Service.GetViewers()).SessionId);
        Assert.True(fixture.IsEncoderRunning);

        // Act
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(200));
        await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(second.Service.GetViewers());
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies application startup exposes typed sanitized failures and releases its media resources without an MVC response.</summary>
    [Theory]
    [InlineData("process", ManagementPlaybackFailureKind.MediaFailure, "media_process_failed")]
    [InlineData("input", ManagementPlaybackFailureKind.MediaFailure, "media_source_failed")]
    [InlineData("timeout", ManagementPlaybackFailureKind.Timeout, "cmaf_startup_timeout")]
    public async Task Service_StartupFailure_ReturnsTypedFailureAndCleansResources(string failure, ManagementPlaybackFailureKind kind, string code)
    {
        // Arrange
        var startupTimeout = failure == "timeout" ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(30);
        await using var fixture = new Fixture
        {
            HoldReadiness = true,
            ProcessFailure = failure == "process" ? new MediaProcessException("PRIVATE diagnostics") : null,
            InputFailure = failure == "input" ? new IOException("Upstream failed.") : null,
            StartupTimeout = startupTimeout
        };
        var started = fixture.BeginServiceStart("viewer");
        if (failure == "timeout")
        {
            await fixture.EncoderStarted.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
            await fixture.StartupClock.WaitForTimerAsync(startupTimeout, TestContext.Current.CancellationToken);
            await fixture.StartupClock.WaitForTimerAsync(startupTimeout, TestContext.Current.CancellationToken);
        }

        // Act
        if (failure == "timeout")
        {
            fixture.StartupClock.Advance(startupTimeout);
        }
        var result = await started.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => !fixture.IsEncoderRunning && !fixture.HasEncoderDirectory && fixture.ActiveInputs == 0);

        // Assert
        var error = Assert.IsType<ManagementPlaybackFailure>(result.Failure);
        Assert.Equal(kind, error.Kind);
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain("PRIVATE", error.Error, StringComparison.Ordinal);
        Assert.Null(result.Presentation);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies known protected playback is application-owned synthetic output and never acquires physical input.</summary>
    [Fact]
    public async Task Service_ProtectedSlate_UsesSyntheticProducerWithoutPhysicalInput()
    {
        // Arrange
        await using var fixture = new Fixture { ProtectedContent = true };
        fixture.Settings.ProtectedContentMode = ProtectedContentMode.StreamSlate;
        var started = fixture.BeginServiceStart("slate");

        // Act
        var result = await started.Start;
        var presentation = Assert.IsType<ManagementPlaybackPresentation>(result.Presentation);
        Assert.True(started.Service.Stop(presentation.SessionId));

        // Assert
        fixture.AssertNoPhysicalInput();
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
        Assert.Empty(fixture.Outputs.GetViewers());
    }

    /// <summary>Verifies live acquisition protection enters the synthetic startup path without hiding mixed failures or ReturnError.</summary>
    /// <param name="useSlate">Whether protected sources should produce a slate.</param>
    /// <param name="mixedFailure">Whether another candidate failed for a non-protection reason.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Service_LiveProtection_AppliesSlatePolicy(bool useSlate, bool mixedFailure)
    {
        // Arrange
        await using var fixture = new Fixture();
        fixture.Settings.ProtectedContentMode = useSlate ? ProtectedContentMode.StreamSlate : ProtectedContentMode.ReturnError;
        fixture.AcquisitionFailure = CreateAcquisitionFailure(
            fixture.PhysicalId, mixedFailure ? PhysicalStreamFailureCategory.Unavailable : PhysicalStreamFailureCategory.ProtectedContent);
        var started = fixture.BeginServiceStart("live-protection");

        // Act
        var result = await started.Start;

        // Assert
        if (useSlate && !mixedFailure)
        {
            Assert.Null(result.Failure);
            var presentation = Assert.IsType<ManagementPlaybackPresentation>(result.Presentation);
            Assert.Empty(presentation.Subtitles);
            var active = Assert.Single(fixture.ActiveStreams.GetActiveStreams());
            Assert.Equal("Protected content slate", active.Flow?.SyntheticSource);
            Assert.Null(active.Flow?.PhysicalDeviceId);
            fixture.AssertNoPhysicalInput(acquisitionAttempted: true);
            Assert.True(started.Service.Stop(presentation.SessionId));
        }
        else
        {
            Assert.Null(result.Presentation);
            var failure = Assert.IsType<ManagementPlaybackFailure>(result.Failure);
            Assert.Equal(ManagementPlaybackFailureKind.SourceAcquisition, failure.Kind);
            var acquisition = Assert.IsType<StreamAcquisitionException>(failure.Acquisition);
            Assert.Same(fixture.AcquisitionFailure, acquisition);
            Assert.Equal(mixedFailure ? "source_unavailable" : "protected_content", acquisition.Code);
            Assert.Equal(0, fixture.EncoderCount);
        }
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies cancellation and slate generation failures cannot turn a protected acquisition into successful playback.</summary>
    /// <param name="cancel">Whether cancellation wins over the protected-content result.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_LiveProtection_CancellationAndSlateFailureRemainExplicit(bool cancel)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            CancelDuringAcquisition = cancel,
            ProcessFailure = cancel ? null : new MediaProcessException("PRIVATE slate generation failure.")
        };
        fixture.Settings.ProtectedContentMode = ProtectedContentMode.StreamSlate;
        fixture.AcquisitionFailure = CreateAcquisitionFailure(fixture.PhysicalId, PhysicalStreamFailureCategory.ProtectedContent);
        var started = fixture.BeginServiceStart("failed-slate");
        ManagementPlaybackStartResult? result = null;

        // Act
        var failure = await Record.ExceptionAsync(async () => result = await started.Start);

        // Assert
        if (cancel)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
        }
        else
        {
            Assert.Null(failure);
            Assert.NotNull(result);
            Assert.Null(result.Presentation);
            var mediaFailure = Assert.IsType<ManagementPlaybackFailure>(result.Failure);
            Assert.Equal("media_process_failed", mediaFailure.Code);
            Assert.DoesNotContain("PRIVATE", mediaFailure.Error, StringComparison.Ordinal);
        }
        Assert.Equal(0, fixture.EncoderCount);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies disabled-channel policy remains a typed application decision without acquiring physical input.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_DisabledChannel_PreservesErrorOrSlatePolicy(bool useSlate)
    {
        // Arrange
        await using var fixture = new Fixture();
        await fixture.DisableChannelAsync();
        fixture.Settings.DisabledChannelMode = useSlate ? DisabledChannelMode.StreamSlate : DisabledChannelMode.ReturnError;
        var started = fixture.BeginServiceStart("disabled");

        // Act
        var result = await started.Start;

        // Assert
        if (useSlate)
        {
            var presentation = Assert.IsType<ManagementPlaybackPresentation>(result.Presentation);
            Assert.True(started.Service.Stop(presentation.SessionId));
            fixture.AssertNoPhysicalInput(ChannelSlateReason.DisabledChannel);
        }
        else
        {
            Assert.Equal(ManagementPlaybackFailureKind.Disabled, Assert.IsType<ManagementPlaybackFailure>(result.Failure).Kind);
            Assert.Equal(0, fixture.EncoderCount);
            Assert.Equal(0, fixture.ActiveInputs);
        }
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies independently counted viewer admission still applies when equivalent plans share one producer.</summary>
    [Fact]
    public async Task Service_ViewerAdmissionLimit_RejectsBeforeCreatingAnotherProducer()
    {
        // Arrange
        await using var fixture = new Fixture();
        await fixture.BeginServiceStart("first").Start;
        await fixture.BeginServiceStart("second").Start;

        // Act
        var rejected = await fixture.BeginServiceStart("third").Start;

        // Assert
        Assert.Equal(ManagementPlaybackFailureKind.AdmissionLimit, Assert.IsType<ManagementPlaybackFailure>(rejected.Failure).Kind);
        Assert.Equal(2, fixture.Outputs.GetViewers().Count);
        Assert.Equal(2, fixture.ActiveStreams.GetActiveStreams().Count);
        Assert.Equal(1, fixture.EncoderCount);
    }

    /// <summary>Verifies both caption and media pumps are owned and terminal before the service reports producer cleanup complete.</summary>
    [Theory]
    [InlineData(false, HardwareVideoEncoder.Software)]
    [InlineData(true, HardwareVideoEncoder.Software)]
    [InlineData(false, HardwareVideoEncoder.Qsv)]
    [InlineData(true, HardwareVideoEncoder.Qsv)]
    [InlineData(false, HardwareVideoEncoder.Vaapi)]
    [InlineData(true, HardwareVideoEncoder.Vaapi)]
    public async Task Service_EmbeddedCaptions_StopObservesEveryOwnedTask(bool captionInputFails, HardwareVideoEncoder encoder)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            CaptionInputFailure = captionInputFails ? new IOException("Caption input failed.") : null,
            ProbeOverride = new MediaProbeResult(
            [
                new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1280, 720, null, null),
                new MediaTrackMetadata(1, MediaTrackType.Audio, "aac", null, null, null, 2, 48_000),
                new MediaTrackMetadata(2, MediaTrackType.Subtitle, "eia_608", null, null, null, null, null)
                {
                    SubtitlePresentation = SubtitlePresentation.WebVtt,
                    IsEmbeddedClosedCaptions = true
                }
            ], null)
        };
        var player = Assert.Single(fixture.Settings.Streaming.VirtualDevices);
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDefaults = new() { AlwaysTranscodeVideo = true, HardwareEncoding = new() { Encoder = encoder, AllowSoftwareFallback = true } },
            VirtualDevices = [player with { Adapter = new AdapterConfiguration(player.Adapter.Kind, System.Text.Json.JsonSerializer.SerializeToElement(new WebPlayerConfiguration
            {
                ExtractEmbeddedCaptions = true
            })) }]
        };
        var started = fixture.BeginServiceStart("captions");
        var result = await started.Start;
        var presentation = Assert.IsType<ManagementPlaybackPresentation>(result.Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(Assert.Single(fixture.Outputs.GetViewers()).State);

        // Act
        Assert.True(started.Service.Stop(presentation.SessionId));
        await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await producer.Tasks.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, fixture.EncoderCount);
        Assert.True(Assert.Single(presentation.Subtitles).IsEmbeddedClosedCaptions);
        Assert.False(fixture.IsEncoderRunning);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.HasEncoderDirectory);
    }

    /// <summary>Caption failure reports its own drained diagnostics without releasing healthy media or duplicating the shared extractor.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(234, false)]
    [InlineData(0, true)]
    [InlineData(234, true)]
    public async Task Service_CaptionSourceEnds_ReportsFailureWithoutStoppingSharedPlayback(int exitCode, bool inputFails)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            EncoderExitCode = exitCode,
            CaptionSourceCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ProbeOverride = new MediaProbeResult(
            [
                new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1280, 720, null, null),
                new MediaTrackMetadata(1, MediaTrackType.Audio, "aac", null, null, null, 2, 48_000),
                new MediaTrackMetadata(2, MediaTrackType.Subtitle, "eia_608", null, null, null, null, null)
                {
                    SubtitlePresentation = SubtitlePresentation.WebVtt,
                    IsEmbeddedClosedCaptions = true
                }
            ], null)
        };
        var player = Assert.Single(fixture.Settings.Streaming.VirtualDevices);
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDevices = [player with { Adapter = new AdapterConfiguration(player.Adapter.Kind, System.Text.Json.JsonSerializer.SerializeToElement(new WebPlayerConfiguration
            {
                ExtractEmbeddedCaptions = true
            })) }]
        };
        var started = fixture.BeginServiceStart("first");
        var first = Assert.IsType<ManagementPlaybackPresentation>((await started.Start).Presentation);
        var joined = fixture.BeginServiceStart("second");
        var second = Assert.IsType<ManagementPlaybackPresentation>((await joined.Start).Presentation);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(fixture.Outputs.GetViewers().First().State);

        // Act
        fixture.CaptionSourceCompletion.SetResult(inputFails ? new IOException("Controlled caption source failure.") : null);
        await WaitUntilAsync(() => fixture.Logger.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == "Log" &&
            Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(call.GetArguments()[2]).Any(pair => pair.Key == "ProcessExitCode")));

        // Assert
        var values = Assert.Single(fixture.Logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == "Log" && Equals(call.GetArguments()[0], LogLevel.Warning))
            .Select(call => Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(call.GetArguments()[2]).ToDictionary(pair => pair.Key, pair => pair.Value)),
            state => state.ContainsKey("ProcessExitCode"));
        Assert.Equal(first.SessionId, values["MediaSessionId"]);
        Assert.Equal(exitCode, values["ProcessExitCode"]);
        Assert.Equal(inputFails ? "source_failure" : "source_eof", values["SourceTerminationCode"]);
        var diagnostics = Assert.IsType<string>(values["DiagnosticTail"]);
        Assert.InRange(diagnostics.Length, 1, 16_384);
        Assert.InRange(diagnostics.Split('\n').Length, 1, 50);
        Assert.EndsWith("final-error", diagnostics, StringComparison.Ordinal);
        Assert.True(started.Service.GetPlaybackStatus(first.SessionId).IsActive);
        Assert.True(joined.Service.GetPlaybackStatus(second.SessionId).IsActive);
        Assert.Equal(2, fixture.EncoderCount);
        Assert.Equal(2, fixture.Outputs.GetViewers().Count);
        Assert.True(started.Service.Stop(first.SessionId));
        Assert.True(joined.Service.Stop(second.SessionId));
        await producer.Stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
    }

    /// <summary>Verifies the trusted shared policy controls extractor processes, input pumps and caption inventories for both viewers.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Service_CaptionPolicy_ControlsSharedExtractorAndInput(bool? configuredPolicy)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            ProbeOverride = new MediaProbeResult(
            [
                new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1280, 720, null, null) { HasClosedCaptions = true },
                new MediaTrackMetadata(1, MediaTrackType.Audio, "aac", null, null, null, 2, 48_000),
                new MediaTrackMetadata(2, MediaTrackType.Subtitle, "webvtt", null, null, null, null, null) { SubtitlePresentation = SubtitlePresentation.WebVtt },
                new MediaTrackMetadata(3, MediaTrackType.Subtitle, "eia_608", null, null, null, null, null)
                {
                    SubtitlePresentation = SubtitlePresentation.WebVtt,
                    IsEmbeddedClosedCaptions = true
                }
            ], null)
        };
        var enabled = configuredPolicy ?? false;
        if (configuredPolicy.HasValue)
        {
            var player = Assert.Single(fixture.Settings.Streaming.VirtualDevices);
            fixture.Settings.Streaming = fixture.Settings.Streaming with
            {
                VirtualDevices = [player with { Adapter = new AdapterConfiguration(player.Adapter.Kind, System.Text.Json.JsonSerializer.SerializeToElement(new WebPlayerConfiguration
                {
                    ExtractEmbeddedCaptions = enabled
                })) }]
            };
        }

        // Act
        var first = fixture.BeginServiceStart("first");
        var presentation = Assert.IsType<ManagementPlaybackPresentation>((await first.Start).Presentation);
        var second = fixture.BeginServiceStart("second");
        var joined = Assert.IsType<ManagementPlaybackPresentation>((await second.Start).Presentation);
        await WaitUntilAsync(() => fixture.ActiveInputs == (enabled ? 2 : 1));

        // Assert
        Assert.Equal(enabled ? 2 : 1, fixture.EncoderCount);
        Assert.Equal(enabled ? 1 : 0, fixture.EncoderRequests.Count(request => request.Arguments.Contains("movie='pipe\\:0'[out+subcc]")));
        Assert.Single(fixture.Outputs.GetDiagnostics());
        Assert.Equal(2, fixture.Outputs.GetViewers().Count);
        Assert.Equal(enabled ? 2 : 1, presentation.Subtitles.Count);
        Assert.Equal(presentation.Subtitles.Select(track => track.SourceIndex), joined.Subtitles.Select(track => track.SourceIndex));
        Assert.Contains(presentation.Subtitles, track => track.SourceIndex == 2 && !track.IsEmbeddedClosedCaptions);
        Assert.All(fixture.ActiveStreams.GetActiveStreams(), stream =>
        {
            Assert.Equal(enabled, stream.Tracks.Any(track => track.IsEmbeddedClosedCaptions));
            Assert.Contains(stream.PhysicalInput!.Tracks, track => track.Codec == "eia_608");
        });
        Assert.True(first.Service.Stop(presentation.SessionId));
        Assert.Single(fixture.Outputs.GetViewers());
        Assert.True(second.Service.Stop(joined.SessionId));
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning);
        Assert.DoesNotContain(fixture.Logger.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == "Log" &&
            Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(call.GetArguments()[2]).Any(pair => pair.Key == "ProcessExitCode"));
    }

    /// <summary>Verifies changing caption policy cannot reuse a warm producer, even before captions have been detected.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_CaptionPolicyChange_DoesNotReuseWarmProducer(bool initialPolicy)
    {
        // Arrange
        await using var fixture = new Fixture();
        var player = Assert.Single(fixture.Settings.Streaming.VirtualDevices);
        fixture.Settings.Streaming = fixture.Settings.Streaming with { KeepWarmPeriodSeconds = 30 };
        void SetPolicy(bool enabled) => fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDevices = [player with { Adapter = new AdapterConfiguration(player.Adapter.Kind, System.Text.Json.JsonSerializer.SerializeToElement(new WebPlayerConfiguration
            {
                ExtractEmbeddedCaptions = enabled
            })) }]
        };
        SetPolicy(initialPolicy);
        var first = fixture.BeginServiceStart("first");
        var presentation = Assert.IsType<ManagementPlaybackPresentation>((await first.Start).Presentation);
        Assert.True(first.Service.Stop(presentation.SessionId));
        Assert.Single(fixture.Outputs.GetDiagnostics());

        // Act
        SetPolicy(!initialPolicy);
        var next = fixture.BeginServiceStart("second");
        var nextPresentation = Assert.IsType<ManagementPlaybackPresentation>((await next.Start).Presentation);

        // Assert
        Assert.NotEqual(presentation.SessionId, nextPresentation.SessionId);
        Assert.Equal(2, fixture.EncoderCount);
        Assert.Equal(2, fixture.Outputs.ActiveOutputCount);
        Assert.Single(fixture.Outputs.GetViewers());
    }

    /// <summary>Verifies disabled caption requests fail explicitly before an extractor or source pump starts.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Service_DisabledCaptionRequest_ReturnsValidationFailure(bool retry)
    {
        // Arrange
        await using var fixture = new Fixture();
        var player = Assert.Single(fixture.Settings.Streaming.VirtualDevices);
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            VirtualDevices = [player with { Adapter = new AdapterConfiguration(player.Adapter.Kind, System.Text.Json.JsonSerializer.SerializeToElement(new WebPlayerConfiguration
            {
                ExtractEmbeddedCaptions = false
            })) }]
        };
        fixture.ProbeOverride = new MediaProbeResult(
        [
            new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1280, 720, null, null),
            new MediaTrackMetadata(1, MediaTrackType.Audio, "aac", null, null, null, 2, 48_000),
            new MediaTrackMetadata(2, MediaTrackType.Subtitle, "eia_608", null, null, null, null, null)
            {
                IsEmbeddedClosedCaptions = true,
                SubtitlePresentation = SubtitlePresentation.WebVtt
            }
        ], null);

        // Act
        var started = fixture.BeginServiceStart("stale", new CmafStreamRequest { SubtitleTrack = 2, EmbeddedCaptions = retry, SubtitlePresentation = SubtitlePresentation.WebVtt });
        var result = await started.Start;

        // Assert
        Assert.Null(result.Presentation);
        Assert.NotNull(result.Failure);
        Assert.Equal(ManagementPlaybackFailureKind.InvalidRequest, result.Failure.Kind);
        Assert.Contains(retry ? "extraction is disabled" : "Source stream index 2 was not found", result.Failure.Error, StringComparison.Ordinal);
        Assert.Equal(0, fixture.EncoderCount);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.Empty(fixture.Outputs.GetViewers());
    }

    /// <summary>Verifies known protected channels start a local slate without acquiring or probing physical input.</summary>
    [Fact]
    public async Task Start_KnownProtectedSlate_StartsSyntheticProducerWithoutPhysicalInput()
    {
        // Arrange
        await using var fixture = new Fixture { ProtectedContent = true };
        fixture.Settings.ProtectedContentMode = ProtectedContentMode.StreamSlate;
        var started = fixture.BeginStart("slate-viewer");

        // Act
        var response = await ResponseAsync(started.Start);
        var viewers = fixture.Outputs.GetViewers().ToArray();
        using (var fragment = Assert.IsType<FileStreamResult>(started.Controller.GetCmafFile(response.SessionId, "chunk-0-00001.m4s")).FileStream)
        {
            Assert.True(fragment.CanRead);
        }
        var stopped = started.Controller.StopCmaf(response.SessionId);

        // Assert
        Assert.Equal(1, fixture.EncoderCount);
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.Single(viewers);
        fixture.AssertNoPhysicalInput();
        Assert.IsType<OkObjectResult>(stopped);
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies actual management startup copies H.264 and already-normalized HEVC while preserving conversion and overrides.</summary>
    [Theory]
    [InlineData("h264", false, null, "copy")]
    [InlineData("hevc", false, null, "libx264")]
    [InlineData("HEVC", false, null, "libx264")]
    [InlineData("hevc", true, null, "copy")]
    [InlineData("hevc", false, CmafPreferredVideo.Source, "copy")]
    [InlineData("h264", false, CmafPreferredVideo.Fallback, "libx264")]
    public async Task Start_HevcDefault_UsesEffectiveCodecAndOverrides(string rawCodec, bool physicallyConverted, CmafPreferredVideo? videoOverride, string encoder)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            ProbeOverride = new MediaProbeResult(
            [
                new MediaTrackMetadata(0, MediaTrackType.Video, rawCodec, null, 1280, 720, null, null) { ScanType = VideoScanType.Progressive, Profile = "Main 10", Level = 123 },
                new MediaTrackMetadata(1, MediaTrackType.Audio, "aac", null, null, null, 2, 48_000)
            ], null)
        };
        fixture.Settings.Streaming = fixture.Settings.Streaming with
        {
            PhysicalDefaults = new PhysicalTranscodeProfile { ConvertHevcToH264 = physicallyConverted },
            VirtualDefaults = new VirtualTranscodeProfile { ConvertHevcToH264 = true }
        };

        // Act
        var started = fixture.BeginStart("viewer", new CmafStreamRequest
        {
            PreferredVideo = CmafPreferredVideo.Source,
            Overrides = new CmafStreamOverrides { Enabled = videoOverride.HasValue, Video = videoOverride }
        });
        Assert.IsType<OkObjectResult>(await started.Start);

        // Assert
        var arguments = Assert.Single(fixture.EncoderRequests).Arguments;
        var index = arguments.ToList().IndexOf("-c:v:0");
        Assert.True(index >= 0);
        Assert.Equal(encoder, arguments[index + 1]);
        Assert.Equal(physicallyConverted ? "h264" : rawCodec,
            Assert.Single(fixture.ActiveStreams.GetActiveStreams()).PhysicalOutput!.Tracks.Single(track => track.Type == MediaTrackType.Video).Codec);
    }

    /// <summary>Verifies advertised-but-undiscovered audio is explicit while legitimate declared video-only startup remains supported.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_VideoOnlyProbe_DistinguishesAdvertisedAudio(bool expectsAudio)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            AudioHint = expectsAudio ? "AC4" : "none",
            ProbeOverride = new MediaProbeResult([new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, 1280, 720, null, null)], null)
        };
        var request = fixture.BeginStart("viewer");

        // Act
        var result = await request.Start;

        // Assert
        if (expectsAudio)
        {
            var failure = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status502BadGateway, failure.StatusCode);
            Assert.Contains("media_audio_missing", System.Text.Json.JsonSerializer.Serialize(failure.Value), StringComparison.Ordinal);
            Assert.Equal(0, fixture.EncoderCount);
        }
        else
        {
            Assert.IsType<OkObjectResult>(result);
        }
    }

    /// <summary>Verifies conversion failures produce a structured gateway error without returning private processor output.</summary>
    [Fact]
    public async Task Start_ProcessorFails_ReturnsSanitizedStructuredFailure()
    {
        // Arrange
        await using var fixture = new Fixture { ProcessFailure = new MediaProcessException("PRIVATE processor detail at http://internal.invalid/source") };
        var request = fixture.BeginStart("viewer", startupTimeout: TimeSpan.FromSeconds(30));

        // Act
        var result = Assert.IsType<ObjectResult>(await request.Start);

        // Assert
        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
        var body = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("media_process_failed", body, StringComparison.Ordinal);
        Assert.Contains("process", body, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal.invalid", body, StringComparison.Ordinal);
    }

    /// <summary>Verifies processor startup exits skip HTTP diagnostics for opaque source identities while preserving HTTP tuner lookup and structured failure cleanup.</summary>
    [Theory]
    [InlineData("unifi-protect", false)]
    [InlineData("rtsp", false)]
    [InlineData("http", true)]
    [InlineData("https", true)]
    public async Task Service_ProcessorExits_DiagnosticsRespectSourceScheme(string scheme, bool usesHttpDiagnostics)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true, DiagnosticUri = new Uri($"{scheme}://source.invalid/camera"), StartupTimeout = TimeSpan.FromSeconds(30) };
        var request = fixture.BeginServiceStart("viewer");
        await fixture.EncoderStarted.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);

        // Act
        await fixture.TerminateEncoderAsync();
        var result = await request.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasEncoderDirectory);

        // Assert
        var error = Assert.IsType<ManagementPlaybackFailure>(result.Failure);
        Assert.Equal(ManagementPlaybackFailureKind.MediaFailure, error.Kind);
        Assert.Equal("media_process_failed", error.Code);
        Assert.Equal("readiness", error.Stage);
        Assert.DoesNotContain("source.invalid", error.Error, StringComparison.Ordinal);
        Assert.Null(result.Presentation);
        _ = fixture.HttpClients.Received(usesHttpDiagnostics ? 1 : 0).CreateClient("StreamProxy");
        var failure = Assert.Single(fixture.Logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == "Log" && Equals(call.GetArguments()[0], LogLevel.Warning))
            .Select(call => Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(call.GetArguments()[2]).ToDictionary(pair => pair.Key, pair => pair.Value)),
            state => state.ContainsKey("StartupStage"));
        Assert.Equal("readiness", failure["StartupStage"]);
        Assert.IsType<int>(failure["ProcessExitCode"]);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>Verifies a terminal upstream subscription failure is returned before the unrelated presentation-readiness deadline.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_UpstreamFails_ReturnsTerminalFailurePromptly(bool processFailure)
    {
        // Arrange
        await using var fixture = new Fixture
        {
            HoldReadiness = true
        };
        var watchdog = TimeSpan.FromSeconds(30);
        var startupTimeout = TimeSpan.FromSeconds(30);
        var releaseSubscription = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception failure = processFailure ? new MediaProcessException("Upstream FFmpeg exited with code 234.") : new IOException("Upstream stream failed.");
        var subscriptionEntered = fixture.HoldInputSubscriptionFailure(failure, releaseSubscription.Task);
        var timestamp = fixture.StartupClock.GetTimestamp();
        var first = fixture.BeginStart("owner", startupTimeout: startupTimeout);
        try
        {
            await subscriptionEntered.WaitAsync(watchdog, TestContext.Current.CancellationToken);
            await fixture.StartupClock.WaitForTimerAsync(startupTimeout, TestContext.Current.CancellationToken);
            await fixture.StartupClock.WaitForTimerAsync(startupTimeout, TestContext.Current.CancellationToken);
            Assert.False(first.Start.IsCompleted);
            Assert.True(fixture.IsEncoderRunning);

            // Act
            releaseSubscription.TrySetResult();
            var result = Assert.IsType<ObjectResult>(await first.Start.WaitAsync(watchdog, TestContext.Current.CancellationToken));

            // Assert
            Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
            var body = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
            Assert.Equal("media_source_failed", body.GetProperty("code").GetString());
            Assert.Equal("source", body.GetProperty("stage").GetString());
            Assert.Equal(timestamp, fixture.StartupClock.GetTimestamp());
            Assert.False(fixture.IsEncoderRunning);
            Assert.False(fixture.HasEncoderDirectory);
            Assert.Empty(fixture.Outputs.GetDiagnostics());
            Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        }
        finally
        {
            releaseSubscription.TrySetResult();
            await first.Start.WaitAsync(watchdog, CancellationToken.None);
        }
    }

    /// <summary>Verifies distinct viewers share media but retain separate URLs, diagnostics, and stop ownership.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_DifferentViewers_ShareProducerAndStopIndependently(bool stopInitiator)
    {
        // Arrange
        await using var fixture = new Fixture();
        var first = fixture.BeginStart("viewer-a");
        var firstResponse = await ResponseAsync(first.Start);
        var second = fixture.BeginStart("viewer-b");
        var secondResponse = await ResponseAsync(second.Start);

        // Act
        first.Cancellation.Cancel();
        using var firstFragment = Assert.IsType<FileStream>(Assert.IsType<FileStreamResult>(first.Controller.GetCmafFile(firstResponse.SessionId, "chunk-0-00001.m4s")).FileStream);
        using var secondFragment = Assert.IsType<FileStream>(Assert.IsType<FileStreamResult>(second.Controller.GetCmafFile(secondResponse.SessionId, "chunk-0-00001.m4s")).FileStream);

        // Assert
        Assert.Equal(1, fixture.EncoderCount);
        var output = Assert.Single(fixture.Outputs.GetDiagnostics());
        Assert.Equal(2, output.ViewerCount);
        Assert.Equal(1, fixture.ActiveInputs);
        Assert.Equal(firstFragment.Name, secondFragment.Name);
        Assert.NotEqual(firstResponse.SessionId, secondResponse.SessionId);
        Assert.Equal($"/api/stream/cmaf/{firstResponse.SessionId}/manifest.mpd", firstResponse.DashManifestUrl);
        Assert.Equal($"/api/stream/cmaf/{secondResponse.SessionId}/master.m3u8", secondResponse.HlsManifestUrl);
        Assert.Equal($"/api/stream/cmaf/{secondResponse.SessionId}/captions-2.vtt", Assert.Single(secondResponse.Subtitles).Url);
        Assert.IsType<FileContentResult>(second.Controller.GetCmafFile(secondResponse.SessionId, "captions-2.vtt"));
        var active = fixture.ActiveStreams.GetActiveStreams();
        Assert.Equal(["viewer-a", "viewer-b"], active.Select(stream => stream.ClientId).Order());
        Assert.Equal(2, active.Select(stream => stream.ClientAddress).Distinct().Count());
        Assert.All(active, stream => Assert.Equal(output.OutputId, stream.Flow!.ReusableOutputId));

        // Act
        var stopped = stopInitiator ? first : second;
        var survivor = stopInitiator ? second : first;
        var stoppedId = stopInitiator ? firstResponse.SessionId : secondResponse.SessionId;
        var survivingId = stopInitiator ? secondResponse.SessionId : firstResponse.SessionId;
        var stop = stopped.Controller.StopCmaf(stoppedId);

        // Assert
        Assert.IsType<OkObjectResult>(stop);
        Assert.IsType<NotFoundObjectResult>(stopped.Controller.GetCmafFile(stoppedId, "manifest.mpd"));
        Assert.IsType<ContentResult>(survivor.Controller.GetCmafFile(survivingId, "manifest.mpd"));
        Assert.Equal(1, Assert.Single(fixture.Outputs.GetDiagnostics()).ViewerCount);
        Assert.Single(fixture.ActiveStreams.GetActiveStreams());
        Assert.True(fixture.IsEncoderRunning);
        Assert.True(File.Exists(firstFragment.Name));

        // Act
        Assert.IsType<OkObjectResult>(survivor.Controller.StopCmaf(survivingId));
        await WaitUntilAsync(() => fixture.ActiveInputs == 0);

        // Assert
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Equal(0, fixture.Outputs.ActiveOutputCount);
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(File.Exists(firstFragment.Name));
    }

    /// <summary>Verifies expiry removes only the idle alias and the final expiry releases the producer.</summary>
    [Fact]
    public async Task Start_OneViewerExpires_ActiveViewerKeepsSharedProducer()
    {
        // Arrange
        await using var fixture = new Fixture();
        var first = fixture.BeginStart("idle");
        var firstResponse = await ResponseAsync(first.Start);
        var second = fixture.BeginStart("active");
        var secondResponse = await ResponseAsync(second.Start);
        Assert.Single(fixture.Outputs.GetDiagnostics());

        // Act
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.IsType<ContentResult>(second.Controller.GetCmafFile(secondResponse.SessionId, "manifest.mpd"));
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 1);

        // Assert
        Assert.Equal(secondResponse.SessionId, Assert.Single(fixture.Outputs.GetViewers()).ViewerSessionId.ToString());
        Assert.IsType<NotFoundObjectResult>(first.Controller.GetCmafFile(firstResponse.SessionId, "manifest.mpd"));
        Assert.Single(fixture.ActiveStreams.GetActiveStreams());
        Assert.Equal(1, fixture.EncoderCount);
        Assert.True(fixture.IsEncoderRunning);
        Assert.Equal(1, fixture.ActiveInputs);

        // Act
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(200));
        await WaitUntilAsync(() => fixture.Outputs.ActiveOutputCount == 0 && fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasEncoderDirectory);

        // Assert
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        Assert.False(fixture.IsEncoderRunning);
    }

    /// <summary>Verifies concurrent starts attach to one pending output and receive independent viewer aliases.</summary>
    [Fact]
    public async Task Start_ConcurrentViewers_SharePendingProducer()
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var first = fixture.BeginStart("viewer-a");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        var second = fixture.BeginStart("viewer-b");
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);
        var pendingOutputs = fixture.Outputs.ActiveOutputCount;
        fixture.PublishReadiness();
        var responses = await Task.WhenAll(ResponseAsync(first.Start), ResponseAsync(second.Start));

        // Assert
        Assert.Equal(1, pendingOutputs);
        Assert.Equal(1, fixture.EncoderCount);
        Assert.Equal(2, Assert.Single(fixture.Outputs.GetDiagnostics()).ViewerCount);
        Assert.NotEqual(responses[0].SessionId, responses[1].SessionId);
        Assert.IsType<ContentResult>(first.Controller.GetCmafFile(responses[0].SessionId, "manifest.mpd"));
        Assert.IsType<ContentResult>(second.Controller.GetCmafFile(responses[1].SessionId, "manifest.mpd"));
    }

    /// <summary>Verifies canceling a joining viewer during startup releases only its alias and preserves the pending producer.</summary>
    [Fact]
    public async Task Start_JoiningViewerCanceled_PreservesPendingProducer()
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var first = fixture.BeginStart("owner");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = fixture.BeginStart("joining");
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);

        // Act
        second.Cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Start);
        fixture.PublishReadiness();
        var response = await ResponseAsync(first.Start);

        // Assert
        Assert.Equal(1, fixture.EncoderCount);
        Assert.Equal(1, Assert.Single(fixture.Outputs.GetDiagnostics()).ViewerCount);
        Assert.Equal("owner", Assert.Single(fixture.ActiveStreams.GetActiveStreams()).ClientId);
        Assert.True(fixture.IsEncoderRunning);
        Assert.IsType<ContentResult>(first.Controller.GetCmafFile(response.SessionId, "manifest.mpd"));
    }

    /// <summary>Verifies a departing initiator cannot cancel or abandon readiness for another pending viewer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_InitiatorLeavesBeforeReadiness_SurvivorReceivesReadyProducer(bool cancelRequest)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var first = fixture.BeginStart("owner");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = fixture.BeginStart("survivor");
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);
        var ownerId = fixture.ActiveStreams.GetActiveStreams().Single(stream => stream.ClientId == "owner").SessionId;

        // Act
        if (cancelRequest)
        {
            first.Cancellation.Cancel();
        }
        else
        {
            Assert.True(fixture.ActiveStreams.RequestStop(ownerId));
        }
        Assert.IsType<EmptyResult>(await first.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        fixture.PublishReadiness();
        var response = await ResponseAsync(second.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        Assert.False(second.Cancellation.IsCancellationRequested);
        Assert.Equal(1, fixture.EncoderCount);
        Assert.Equal(1, Assert.Single(fixture.Outputs.GetDiagnostics()).ViewerCount);
        Assert.Equal("survivor", Assert.Single(fixture.ActiveStreams.GetActiveStreams()).ClientId);
        Assert.True(fixture.IsEncoderRunning);
        Assert.IsType<ContentResult>(second.Controller.GetCmafFile(response.SessionId, "manifest.mpd"));
        Assert.IsType<NotFoundObjectResult>(first.Controller.GetCmafFile(ownerId, "manifest.mpd"));

        // Act
        Assert.IsType<OkObjectResult>(second.Controller.StopCmaf(response.SessionId));
        await WaitUntilAsync(() => fixture.ActiveInputs == 0);

        // Assert
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
    }

    /// <summary>Verifies releasing all pending viewers cancels producer work and cleans its input, process, and directory.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_AllViewersLeaveBeforeReadiness_CleansProducer(bool cancelRequests)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var first = fixture.BeginStart("owner");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = fixture.BeginStart("joining");
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);

        // Act
        if (cancelRequests)
        {
            first.Cancellation.Cancel();
            second.Cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Start);
        }
        else
        {
            Assert.Equal(1, fixture.ActiveStreams.RequestStopByClientId("owner"));
            Assert.Equal(1, fixture.ActiveStreams.RequestStopByClientId("joining"));
            Assert.IsType<EmptyResult>(await second.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        Assert.IsType<EmptyResult>(await first.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasEncoderDirectory);

        // Assert
        Assert.Equal(0, fixture.Outputs.ActiveOutputCount);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
    }

    /// <summary>A circuit stop returns while pending cleanup is held, and the service still observes and joins that cleanup.</summary>
    [Fact]
    public async Task Service_StopPendingViewerFromCircuit_DispatchesAndJoinsCleanupWithoutBlockingCaller()
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = Substitute.For<ICmafOutputCoordinator>();
        outputs.AcquireAsync(Arg.Any<StreamTransformKey>(), Arg.Any<StreamSessionId>(), Arg.Any<Func<CancellationToken, ValueTask<CmafOutputRegistration>>>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(call => fixture.Outputs.AcquireAsync(
                call.Arg<StreamTransformKey>(), call.Arg<StreamSessionId>(), call.Arg<Func<CancellationToken, ValueTask<CmafOutputRegistration>>>(),
                call.Arg<TimeSpan>(), call.Arg<CancellationToken>()));
        outputs.ReleaseViewerAsync(Arg.Any<StreamSessionId>(), Arg.Any<string?>()).Returns(call =>
            new ValueTask<bool>(ReleaseViewerAsync(call.Arg<StreamSessionId>(), call.Arg<string?>())));
        outputs.ReleaseOutputAsync(Arg.Any<StreamSessionId>(), Arg.Any<string?>()).Returns(call =>
            fixture.Outputs.ReleaseOutputAsync(call.Arg<StreamSessionId>(), call.Arg<string?>()));
        outputs.GetViewers().Returns(_ => fixture.Outputs.GetViewers());
        fixture.PlaybackOutputs = outputs;
        var started = fixture.BeginServiceStart("circuit");
        await fixture.EncoderStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var id = Assert.Single(fixture.ActiveStreams.GetActiveStreams()).SessionId;

        async Task<bool> ReleaseViewerAsync(StreamSessionId viewer, string? code)
        {
            releaseEntered.TrySetResult();
            await allowRelease.Task;
            return await fixture.Outputs.ReleaseViewerAsync(viewer, code);
        }

        // Act
        var stop = Task.Run(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            try
            {
                return fixture.ActiveStreams.RequestStop(id);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        });
        try
        {
            await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var accepted = await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var disposal = started.Service.DisposeAsync().AsTask();

            // Assert
            Assert.True(accepted);
            Assert.False(disposal.IsCompleted);
            allowRelease.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True((await started.Start.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).IsCanceled);
            await WaitUntilAsync(() => fixture.ActiveInputs == 0 && !fixture.IsEncoderRunning && !fixture.HasEncoderDirectory);
            Assert.Empty(fixture.Outputs.GetViewers());
            Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        }
        finally
        {
            allowRelease.TrySetResult();
            await stop;
        }
    }

    /// <summary>Verifies producer-owned failure or deadline still reaches a surviving viewer after the initiator leaves.</summary>
    /// <param name="encoderExits">Whether the encoder exits explicitly instead of exhausting its controlled startup deadline.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_ProducerFailsAfterInitiatorLeaves_SurvivorReceivesFailureAndCleanup(bool encoderExits)
    {
        // Arrange
        await using var fixture = new Fixture { HoldReadiness = true };
        var startupTimeout = TimeSpan.FromSeconds(2);
        var first = fixture.BeginStart("owner", startupTimeout: startupTimeout);
        await fixture.EncoderStarted.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);
        await fixture.StartupClock.WaitForTimerAsync(startupTimeout, TestContext.Current.CancellationToken);
        await fixture.StartupClock.WaitForTimerAsync(startupTimeout, TestContext.Current.CancellationToken);
        var second = fixture.BeginStart("survivor", startupTimeout: TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => fixture.Outputs.GetViewers().Count == 2);
        var producer = Assert.IsType<ManagementPlaybackService.PendingCmafOutput>(fixture.Outputs.GetViewers().First().State);
        first.Cancellation.Cancel();
        Assert.IsType<EmptyResult>(await first.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken));

        // Act
        if (encoderExits)
        {
            await fixture.TerminateEncoderAsync();
        }
        else
        {
            fixture.StartupClock.Advance(startupTimeout);
        }
        var result = Assert.IsType<ObjectResult>(await second.Start.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken));
        await producer.Stopped.WaitAsync(BunitContext.WaitTimeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(second.Cancellation.IsCancellationRequested);
        Assert.Equal(encoderExits ? StatusCodes.Status502BadGateway : StatusCodes.Status504GatewayTimeout, result.StatusCode);
        Assert.Equal(0, fixture.Outputs.ActiveOutputCount);
        Assert.Empty(fixture.Outputs.GetViewers());
        Assert.Empty(fixture.ActiveStreams.GetActiveStreams());
        Assert.Equal(0, fixture.ActiveInputs);
        Assert.False(fixture.IsEncoderRunning);
        Assert.False(fixture.HasEncoderDirectory);
    }

    /// <summary>Verifies sharing does not bypass the independently counted viewer admission limit.</summary>
    [Fact]
    public async Task Start_ThirdViewer_StillEnforcesViewerLimit()
    {
        // Arrange
        await using var fixture = new Fixture();
        await ResponseAsync(fixture.BeginStart("viewer-a").Start);
        await ResponseAsync(fixture.BeginStart("viewer-b").Start);

        // Act
        var third = await fixture.BeginStart("viewer-c").Start;

        // Assert
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(third).StatusCode);
        Assert.Equal(2, fixture.ActiveStreams.GetActiveStreams().Count);
        Assert.Equal(2, fixture.Outputs.GetViewers().Count);
        Assert.Equal(1, fixture.EncoderCount);
        Assert.Single(fixture.Outputs.GetDiagnostics());
    }

    /// <summary>Verifies media settings and exact source provenance continue to isolate producers even for the same client identity.</summary>
    [Theory]
    [InlineData("audio")]
    [InlineData("quality")]
    [InlineData("profile")]
    [InlineData("physical")]
    [InlineData("channel")]
    [InlineData("tune")]
    [InlineData("generation")]
    [InlineData("normalization")]
    public async Task Start_DifferentPlanOrSource_DoesNotShare(string change)
    {
        // Arrange
        await using var fixture = new Fixture();
        var baselineRequest = new CmafStreamRequest { PreferredVideo = change == "profile" ? CmafPreferredVideo.Fallback : CmafPreferredVideo.Source };
        var first = fixture.BeginStart("same-viewer", baselineRequest);
        var firstResponse = await ResponseAsync(first.Start);
        var request = baselineRequest;
        var channel = "7.1";
        switch (change)
        {
            case "audio": request = request with { PreferredAudio = CmafPreferredAudio.Fallback, FallbackAudio = CmafFallbackAudio.Ac3 }; break;
            case "quality": request = request with { Quality = WebPlayerQuality.Low }; break;
            case "profile": fixture.Settings.Streaming = fixture.Settings.Streaming with { VirtualDefaults = new VirtualTranscodeProfile { VideoQuality = 18 } }; break;
            case "physical": fixture.PhysicalId = PhysicalDeviceId.New(); break;
            case "channel": channel = "9.1"; break;
            case "tune": fixture.TuneKey = "replacement-frequency"; break;
            case "generation": fixture.PhysicalRuntime = Substitute.For<IPhysicalTunerDevice>(); break;
            case "normalization": fixture.Settings.Streaming = fixture.Settings.Streaming with { PhysicalDefaults = new PhysicalTranscodeProfile { VideoQuality = 18 } }; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        // Act
        var second = fixture.BeginStart("same-viewer", request, channel);
        var secondResponse = await ResponseAsync(second.Start);

        // Assert
        Assert.Equal(2, fixture.EncoderCount);
        Assert.Equal(2, fixture.Outputs.ActiveOutputCount);
        using var firstFile = Assert.IsType<FileStream>(Assert.IsType<FileStreamResult>(first.Controller.GetCmafFile(firstResponse.SessionId, "chunk-0-00001.m4s")).FileStream);
        using var secondFile = Assert.IsType<FileStream>(Assert.IsType<FileStreamResult>(second.Controller.GetCmafFile(secondResponse.SessionId, "chunk-0-00001.m4s")).FileStream);
        Assert.NotEqual(firstFile.Name, secondFile.Name);
        Assert.Equal(2, fixture.ActiveInputs);
    }

    private static async Task<CmafStreamResponse> ResponseAsync(Task<IActionResult> start) =>
        Assert.IsType<CmafStreamResponse>(Assert.IsType<OkObjectResult>(await start).Value);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException("The expected CMAF sharing state did not become observable.");
            }
            await Task.Delay(10);
        }
    }

    private static StreamAcquisitionException CreateAcquisitionFailure(PhysicalDeviceId preferredId, PhysicalStreamFailureCategory fallbackCategory)
    {
        var failures = new[] { (DeviceId: preferredId, Category: PhysicalStreamFailureCategory.ProtectedContent), (DeviceId: PhysicalDeviceId.New(), Category: fallbackCategory) }
            .Select(candidate => new StreamAcquisitionCandidateFailure
            {
                DeviceId = candidate.DeviceId,
                ChannelId = new SourceChannelId(candidate.DeviceId, "7.1"),
                Category = candidate.Category,
                Code = candidate.Category == PhysicalStreamFailureCategory.ProtectedContent ? "protected_content" : "source_unavailable",
                Message = "Controlled physical source failure.",
                Retryable = candidate.Category != PhysicalStreamFailureCategory.ProtectedContent
            }).ToArray();
        return StreamAcquisitionException.Create(failures, failures.Select(failure => new IOException(failure.Message)).ToArray());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "cmaf-sharing-artifacts", Guid.NewGuid().ToString("N")));
        private readonly ConcurrentQueue<(Process Observer, string Directory)> _encoders = new();
        private readonly ConcurrentQueue<MediaProcessRequest> _encoderRequests = new();
        private readonly ConcurrentQueue<Task> _hardwareProbeExits = new();
        private readonly TaskCompletionSource _hardwareProbeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentBag<Task> _outputCleanups = [];
        private readonly TaskCompletionSource _encoderStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondEncoderStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> _sourceCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<CancellationTokenSource> _cancellations = [];
        private readonly List<Task<IActionResult>> _starts = [];
        private readonly List<Task<ManagementPlaybackStartResult>> _serviceStarts = [];
        private readonly ILineupSettingsService _settings = Substitute.For<ILineupSettingsService>();
        private readonly ITunerStreamMultiplexer _multiplexer = Substitute.For<ITunerStreamMultiplexer, IEffectiveTunerStreamMultiplexer>();
        private readonly IMediaProbeService _probe = Substitute.For<IMediaProbeService>();
        private readonly IMediaProcessFactory _processes = Substitute.For<IMediaProcessFactory>();
        private readonly IProtectedContentSlateService _slates = Substitute.For<IProtectedContentSlateService>();
        private readonly IStreamingRouteResolver _routes = Substitute.For<IStreamingRouteResolver>();
        private readonly HttpClient _diagnosticClient = new(new UnavailableDiagnostics());
        private readonly StreamingTopologyStore _topology;
        private readonly TransientDataStore _files;
        private int _activeInputs;
        private int _activeSelections;
        private int _subscriptions;
        private ManagementPlaybackService? _playback;
        private ITunerStreamMultiplexer? _playbackMultiplexer;
        private string _sourceKind = "test";

        /// <summary>Gets or sets the captured physical generation used by resolved routes.</summary>
        internal IPhysicalTunerDevice PhysicalRuntime { get; set; } = Substitute.For<IPhysicalTunerDevice>();

        /// <summary>Gets or sets the exact physical tune identity.</summary>
        internal string TuneKey { get; set; } = "none";

        /// <summary>Creates isolated SQLite storage, deterministic source capabilities, and real process ownership.</summary>
        internal Fixture()
        {
            _files = new TransientDataStore(_root.FullName);
            _topology = new StreamingTopologyStore(new PooledDbContextFactory<EpgDbContext>(
                new DbContextOptionsBuilder<EpgDbContext>().UseSqlite($"Data Source={Path.Combine(_root.FullName, "topology.db")};Pooling=False").Options));
            _settings.Settings.Returns(Settings);
            HttpClients.CreateClient("StreamProxy").Returns(_diagnosticClient);
            Outputs = new CmafOutputCoordinator(Clock, TimeSpan.FromMilliseconds(200));
            _routes.ResolveVirtualAsync(Arg.Any<VirtualDeviceId>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => Route(call.Arg<string>()));
            _multiplexer.SubscribeFirstAvailableAsync(Arg.Any<ResolvedStreamingRoute>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (AcquisitionFailure is not null)
                    {
                        if (CancelDuringAcquisition)
                        {
                            _cancellations[^1].Cancel();
                        }
                        throw AcquisitionFailure;
                    }
                    Interlocked.Increment(ref _activeSelections);
                    return new ResolvedTunerStream(call.Arg<ResolvedStreamingRoute>().Candidates[0], new BlockingInput(() => Interlocked.Decrement(ref _activeSelections)));
                });
            _multiplexer.SubscribeAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(_ =>
            {
                var subscription = Interlocked.Increment(ref _subscriptions);
                if (subscription == 1)
                {
                    FirstInputJoinedReservedSource = ActiveSelections > 0;
                }
                if (subscription == 2 && CaptionInputFailure is not null)
                {
                    throw CaptionInputFailure;
                }
                if (InputFailure is not null)
                {
                    throw InputFailure;
                }
                Interlocked.Increment(ref _activeInputs);
                return new BlockingInput(() => Interlocked.Decrement(ref _activeInputs),
                    subscription == 2 && CaptionSourceCompletion is not null ? CaptionSourceCompletion.Task : _sourceCompletion.Task);
            });
            var effective = (IEffectiveTunerStreamMultiplexer)_multiplexer;
            effective.GetEffectiveSource(Arg.Any<MediaProbeResult>(), Arg.Any<PhysicalTranscodeProfile>())
                .Returns(call => SourceDeinterlacePlanner.CreateEffectiveSource(call.Arg<MediaProbeResult>(), call.Arg<PhysicalTranscodeProfile>()));
            effective.SubscribeEffectiveAsync(
                Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<string>(), Arg.Any<MediaProbeResult>(),
                Arg.Any<PhysicalTranscodeProfile>(), Arg.Any<LineupSettings>(), Arg.Any<CancellationToken>(), true)
                .Returns(call => _multiplexer.SubscribeAsync(call.Arg<StreamAcquisitionDescriptor>(), call.Arg<StreamAcquisitionFactory>(), call.Arg<CancellationToken>(), processingInput: true));
            _probe.ProbeAsync(
                Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(_ => ProbeOverride ?? new MediaProbeResult(
                [
                    new MediaTrackMetadata(0, MediaTrackType.Video, "h264", null, null, null, null, null),
                    new MediaTrackMetadata(1, MediaTrackType.Audio, "aac", null, null, null, 2, 48_000) { IsDefault = true },
                    new MediaTrackMetadata(2, MediaTrackType.Subtitle, "webvtt", null, null, null, null, null)
                    {
                        SubtitlePresentation = SubtitlePresentation.WebVtt,
                        Title = "English",
                        Language = "eng"
                    }
                ], null));
            _processes.Start(Arg.Any<MediaProcessRequest>()).Returns(call => MediaProcessAdmission.Start(
                () => StartEncoder(call.Arg<MediaProcessRequest>()), Admission, call.Arg<MediaProcessRequest>().WorkingDirectory));
            _slates.StartCmaf(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ChannelSlateReason>()).Returns(call => StartEncoder(new MediaProcessRequest
            {
                FileName = "synthetic-slate",
                Arguments = [],
                WorkingDirectory = Path.GetDirectoryName(call.ArgAt<string>(1))
            }));
        }

        /// <summary>Gets the controllable logical inactivity clock.</summary>
        internal LogicalClock Clock { get; } = new();

        /// <summary>Gets the controlled startup deadline clock, independent of coordinator inactivity.</summary>
        internal ControlledTimeProvider StartupClock { get; } = new();

        /// <summary>Completes the retained input independently of viewer and process cancellation.</summary>
        internal void EndSource(Exception? failure) => _sourceCompletion.TrySetResult(failure);

        /// <summary>Gets the real shared-output coordinator.</summary>
        internal CmafOutputCoordinator Outputs { get; }

        /// <summary>Gets or sets the service-only coordinator override for controlled asynchronous viewer release.</summary>
        internal ICmafOutputCoordinator? PlaybackOutputs { get; set; }

        /// <summary>Gets independently admitted viewer diagnostics.</summary>
        internal ActiveStreamRegistry ActiveStreams { get; } = new();

        /// <summary>Gets captured structured management-playback logs.</summary>
        internal ILogger<ManagementPlaybackService> Logger { get; set; } = Substitute.For<ILogger<ManagementPlaybackService>>();

        /// <summary>Gets or sets the diagnostic processor's exit code after input completion, or null for a quiet waiting processor.</summary>
        internal int? EncoderExitCode { get; set; }

        /// <summary>Gets mutable trusted settings for plan-isolation checks.</summary>
        internal LineupSettings Settings { get; } = new()
        {
            MaximumConcurrentStreams = 2,
            Streaming = new StreamingConfiguration { VirtualDevices = [WebPlayerVirtualTunerDriver.CreateBuiltIn()], KeepWarmPeriodSeconds = 0 }
        };

        /// <summary>Gets or sets the exact physical source selected by subsequent requests.</summary>
        internal PhysicalDeviceId PhysicalId { get; set; } = PhysicalDeviceId.New();

        /// <summary>Gets or sets whether startup waits for explicitly published readiness artifacts.</summary>
        internal bool HoldReadiness { get; set; }

        /// <summary>Gets or sets a terminal failure from the upstream producer subscription.</summary>
        internal Exception? InputFailure { get; set; }

        /// <summary>Gets or sets the classified failure after equivalent source acquisition is exhausted.</summary>
        internal StreamAcquisitionException? AcquisitionFailure { get; set; }

        /// <summary>Gets or sets whether the viewer cancels immediately before acquisition reports protection.</summary>
        internal bool CancelDuringAcquisition { get; set; }

        /// <summary>Gets or sets the embedded-caption input failure independently of the media input.</summary>
        internal Exception? CaptionInputFailure { get; set; }

        /// <summary>Gets or sets independently controlled caption-source completion for exit-diagnostic checks.</summary>
        internal TaskCompletionSource<Exception?>? CaptionSourceCompletion { get; set; }

        /// <summary>Gets or sets the complete application startup deadline.</summary>
        internal TimeSpan? StartupTimeout { get; set; }

        /// <summary>Gets or sets a terminal failure while creating the output processor.</summary>
        internal MediaProcessException? ProcessFailure { get; set; }

        /// <summary>Gets or sets a failure launching the software replacement after hardware initialization fails.</summary>
        internal MediaProcessException? FallbackProcessFailure { get; set; }

        /// <summary>Gets or sets whether the synthetic encoder-list probe reports no requested encoder.</summary>
        internal bool HardwareUnavailable { get; set; }

        /// <summary>Gets or sets whether a verified hardware encoder fails during playback initialization.</summary>
        internal bool FailHardwareInitialization { get; set; }

        /// <summary>Gets or sets whether the owned hardware probe stays pending until cancellation.</summary>
        internal bool HoldHardwareProbe { get; set; }

        /// <summary>Gets or sets real processing admission for bounded ownership regressions.</summary>
        internal MediaWorkAdmission? Admission { get; set; }

        /// <summary>Gets exit signals observed before hardware-probe ownership transfers to the runtime.</summary>
        internal IReadOnlyList<Task> HardwareProbeExits => _hardwareProbeExits.ToArray();

        /// <summary>Gets notification that the hardware probe process has started.</summary>
        internal Task HardwareProbeStarted => _hardwareProbeStarted.Task;

        /// <summary>Gets whether failed-attempt media was still present when software fallback started.</summary>
        internal bool HadStaleFilesAtFallbackStart { get; private set; }

        /// <summary>Gets whether an owned presentation session directory remains, including failures before encoder launch.</summary>
        internal bool HasPresentationWorkspace => Directory.EnumerateDirectories(_root.FullName, "*", SearchOption.AllDirectories)
            .Any(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _));

        /// <summary>Gets or sets deterministic probe metadata for audio-discovery regressions.</summary>
        internal MediaProbeResult? ProbeOverride { get; set; }

        /// <summary>Gets or sets the source's normalized audio declaration.</summary>
        internal string? AudioHint { get; set; }

        /// <summary>Gets or sets the non-secret source diagnostic identity independently of media acquisition.</summary>
        internal Uri? DiagnosticUri { get; set; }

        /// <summary>Gets the HTTP factory used only for applicable tuner diagnostics.</summary>
        internal IHttpClientFactory HttpClients { get; } = Substitute.For<IHttpClientFactory>();

        /// <summary>Gets or sets whether route metadata marks the source as protected.</summary>
        internal bool ProtectedContent { get; set; }

        /// <summary>Gets notification that the real encoder process has started.</summary>
        internal Task EncoderStarted => _encoderStarted.Task;

        /// <summary>Gets notification that the replacement or independently planned producer has started its encoder.</summary>
        internal Task SecondEncoderStarted => _secondEncoderStarted.Task;

        /// <summary>Gets the number of actual encoder processes started.</summary>
        internal int EncoderCount => _encoders.Count;

        /// <summary>Gets the exact FFmpeg requests issued by the management controller.</summary>
        internal IReadOnlyList<MediaProcessRequest> EncoderRequests => _encoderRequests.ToArray();

        /// <summary>Gets whether any owned encoder process remains alive.</summary>
        internal bool IsEncoderRunning => _encoders.Any(encoder => !encoder.Observer.HasExited);

        /// <summary>Gets whether the original encoder exited before the replacement was observed.</summary>
        internal bool FirstEncoderExited => _encoders.First().Observer.HasExited;

        /// <summary>Gets whether any owned producer directory remains on disk.</summary>
        internal bool HasEncoderDirectory => _encoders.Any(encoder => Directory.Exists(encoder.Directory));

        /// <summary>Gets the number of live producer input subscriptions.</summary>
        internal int ActiveInputs => Volatile.Read(ref _activeInputs);

        /// <summary>Gets the number of source selection subscriptions that have not been released.</summary>
        internal int ActiveSelections => Volatile.Read(ref _activeSelections);

        /// <summary>Gets whether the first processing input could join the selected source.</summary>
        internal bool FirstInputJoinedReservedSource { get; private set; }

        /// <summary>Holds an upstream subscription pending until its terminal failure is explicitly released.</summary>
        /// <param name="failure">The terminal exception returned by the controlled source subscription.</param>
        /// <param name="release">The gate permitting the subscription to report its failure.</param>
        /// <returns>Notification that the producer has reached the pending source subscription.</returns>
        internal Task HoldInputSubscriptionFailure(Exception failure, Task release)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _multiplexer.Configure().SubscribeAsync(Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(call => FailAsync(call.Arg<CancellationToken>()));
            return entered.Task;

            async ValueTask<Stream> FailAsync(CancellationToken cancellationToken)
            {
                entered.TrySetResult();
                await release.WaitAsync(cancellationToken);
                throw failure;
            }
        }

        /// <summary>Starts the application service directly, with no controller, HTTP context, or action result.</summary>
        internal (ManagementPlaybackService Service, CancellationTokenSource Cancellation, Task<ManagementPlaybackStartResult> Start) BeginServiceStart(string clientId, CmafStreamRequest? request = null)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            _cancellations.Add(cancellation);
            _playback ??= new ManagementPlaybackService(
                HttpClients, Substitute.For<ILineupGuideReader>(), _settings, _topology, _probe, ActiveStreams,
                _slates, _playbackMultiplexer ?? _multiplexer, Logger,
                timeProvider: StartupClock, transientData: _files, mediaProcessFactory: _processes, streamRoutes: _routes,
                cmafOutputs: PlaybackOutputs ?? Outputs, cmafStartupTimeout: StartupTimeout, mediaWork: Admission);
            var start = _playback.StartAsync("7.1", (request ?? new CmafStreamRequest()) with { ClientId = clientId },
                $"127.0.0.1:{10_000 + _cancellations.Count}", cancellationToken: cancellation.Token);
            _serviceStarts.Add(start);
            return (_playback, cancellation, start);
        }

        /// <summary>Starts a real controller request with its own client metadata and cancellation lifetime.</summary>
        internal (StreamController Controller, CancellationTokenSource Cancellation, Task<IActionResult> Start) BeginStart(
            string clientId,
            CmafStreamRequest? request = null,
            string channel = "7.1",
            TimeSpan? startupTimeout = null
        )
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            _cancellations.Add(cancellation);
            var httpClients = Substitute.For<IHttpClientFactory>();
            httpClients.CreateClient("StreamProxy").Returns(_diagnosticClient);
            var controller = new StreamController(
                httpClients, Substitute.For<ILineupGuideReader>(), _settings, _topology, _probe, ActiveStreams,
                _slates, _multiplexer, NullLogger<StreamController>.Instance,
                timeProvider: StartupClock, transientData: _files, mediaProcessFactory: _processes, streamRoutes: _routes, cmafOutputs: Outputs, cmafStartupTimeout: startupTimeout)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { RequestAborted = cancellation.Token }
                }
            };
            controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
            controller.HttpContext.Connection.RemotePort = 10_000 + _cancellations.Count;
            var start = controller.StartCmafStream(channel, (request ?? new CmafStreamRequest()) with { ClientId = clientId });
            _starts.Add(start);
            return (controller, cancellation, start);
        }

        /// <summary>Verifies synthetic playback did not probe or subscribe to physical input, optionally after a failed acquisition.</summary>
        internal void AssertNoPhysicalInput(ChannelSlateReason reason = ChannelSlateReason.ContentProtected, bool acquisitionAttempted = false)
        {
            if (acquisitionAttempted)
            {
                Assert.Single(_multiplexer.ReceivedCalls());
                _ = _multiplexer.Received(1).SubscribeFirstAvailableAsync(Arg.Any<ResolvedStreamingRoute>(), Arg.Any<CancellationToken>());
            }
            else
            {
                Assert.Empty(_multiplexer.ReceivedCalls());
            }
            Assert.Empty(_probe.ReceivedCalls());
            _processes.DidNotReceive().Start(Arg.Any<MediaProcessRequest>());
            _slates.Received(1).StartCmaf(Arg.Any<string>(), Arg.Any<string>(), reason);
        }

        /// <summary>Disables the fixture's source channel in the real topology store.</summary>
        internal async Task DisableChannelAsync()
        {
            var source = new SourceChannelId(PhysicalId, "7.1");
            await _topology.ReconcileAsync(
                PhysicalId, [new PhysicalSourceChannel { Id = source, ProviderNumber = "7.1", ProviderName = "Disabled" }], TestContext.Current.CancellationToken);
            await _topology.SetEnabledAsync(source, enabled: false, TestContext.Current.CancellationToken);
        }

        /// <summary>Releases readiness for current and subsequent encoders using deterministic manifests, fragments, and captions.</summary>
        internal void PublishReadiness()
        {
            HoldReadiness = false;
            foreach (var encoder in _encoders)
            {
                PublishReadiness(encoder.Directory);
            }
        }

        /// <summary>Uses the real graph and fills the startup reservation before returning the probe metadata.</summary>
        internal void UseBufferedSource(IStreamingSessionGraph graph, System.IO.Pipelines.Pipe pipe, MediaProbeResult source)
        {
            _sourceKind = "hdhomerun";
            var lease = Substitute.For<IPhysicalStreamLease>();
            lease.Stream.Returns(pipe.Reader.AsStream());
            PhysicalRuntime.OpenStreamAsync(Arg.Any<PhysicalStreamRequest>(), Arg.Any<CancellationToken>()).Returns(lease);
            _playbackMultiplexer = new TunerStreamMultiplexer(graph, _processes, NullLogger<TunerStreamMultiplexer>.Instance);
            _probe.Configure().ProbeAsync(
                    Arg.Any<StreamAcquisitionDescriptor>(), Arg.Any<StreamAcquisitionFactory>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var token = call.Arg<CancellationToken>();
                    await using var observer = await graph.AcquireAsync(call.Arg<StreamAcquisitionDescriptor>(), call.Arg<StreamAcquisitionFactory>(), token);
                    var data = new byte[CmafStreamPlanner.ReducedInputProbeBytes];
                    var write = pipe.Writer.WriteAsync(data, token);
                    await observer.Stream.ReadExactlyAsync(data, token);
                    await write;
                    return source;
                });
        }

        /// <summary>Exits owned encoders before readiness without using external hardware or network requests.</summary>
        internal async Task TerminateEncoderAsync()
        {
            foreach (var encoder in _encoders)
            {
                encoder.Observer.Kill(entireProcessTree: true);
                await encoder.Observer.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
        }

        private static void PublishReadiness(string directory)
        {
            File.WriteAllText(Path.Combine(directory, "manifest.mpd"), """
                <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"><Period>
                  <AdaptationSet contentType="video"><Representation id="0" codecs="avc1.64001f" /></AdaptationSet>
                  <AdaptationSet contentType="audio"><Representation id="1" codecs="mp4a.40.2" /></AdaptationSet>
                </Period></MPD>
                """);
            File.WriteAllText(Path.Combine(directory, "master.m3u8"), "#EXTM3U\n");
            File.WriteAllText(Path.Combine(directory, "captions-2.vtt"), "WEBVTT\n\n00:00:00.000 --> 00:00:02.000\nCaption\n");
            foreach (var representation in new[] { 0, 1 })
            {
                File.WriteAllBytes(Path.Combine(directory, $"init-{representation}.mp4"), [0]);
                File.WriteAllBytes(Path.Combine(directory, $"chunk-{representation}-00001.m4s"), [0]);
                File.WriteAllBytes(Path.Combine(directory, $"chunk-{representation}-00002.m4s"), [0]);
            }
        }

        /// <summary>Invoked before launching an owned playback encoder.</summary>
        internal Action<MediaProcessRequest>? BeforeEncoderStarts { get; set; }

        private Process StartEncoder(MediaProcessRequest request)
        {
            var hardwareProbe = request.Arguments.Contains("-encoders") ||
                request.Arguments.Contains("-frames:v") && request.Arguments.Contains("testsrc2=size=128x128:rate=25");
            foreach (var viewer in Outputs.GetViewers())
            {
                if (viewer.State is ManagementPlaybackService.PendingCmafOutput output)
                {
                    _outputCleanups.Add(output.Stopped);
                }
            }
            if (!hardwareProbe && ProcessFailure is not null)
            {
                throw ProcessFailure;
            }
            if (!hardwareProbe && request.Arguments.Contains("libx264") && FallbackProcessFailure is not null)
            {
                throw FallbackProcessFailure;
            }
            var directory = hardwareProbe ? _root.FullName : request.WorkingDirectory ?? _encoders.LastOrDefault().Directory
                ?? throw new InvalidOperationException("The CMAF encoder request is missing its owned output directory.");
            if (!hardwareProbe)
            {
                _encoderRequests.Enqueue(request);
                BeforeEncoderStarts?.Invoke(request);
            }
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Lineup.TestSupport.FakeFFmpeg", configuration, "Lineup.TestSupport.FakeFFmpeg.dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.Environment.Remove("LINEUP_FAKE_FFMPEG_FAIL");
            start.Environment.Remove("LINEUP_FAKE_FFMPEG_HARDWARE_MODE");
            start.Environment.Remove("LINEUP_FAKE_FFMPEG_HARDWARE_LOG");
            start.ArgumentList.Add(executable);
            IReadOnlyList<string> arguments = hardwareProbe
                ? HoldHardwareProbe ? ["orphan", Path.Combine(_root.FullName, "hardware-probe.ready")]
                    : HardwareUnavailable ? ["probe-json", "No requested encoder"] : request.Arguments
                : FailHardwareInitialization ? request.Arguments
                : EncoderExitCode is int exitCode
                ? new[] { "diagnostics", "65536", exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture), "hold" }
                : ["hold"];
            if (hardwareProbe && !HardwareUnavailable && !HoldHardwareProbe || !hardwareProbe && FailHardwareInitialization)
            {
                start.Environment["LINEUP_FAKE_FFMPEG_HARDWARE_MODE"] = "probe-passes-playback-fails";
            }
            if (!hardwareProbe && FailHardwareInitialization)
            {
                if (request.Arguments.Contains("h264_nvenc"))
                {
                    File.WriteAllText(Path.Combine(directory, "hardware-attempt-stale.m4s"), "failed-attempt media");
                }
                else
                {
                    HadStaleFilesAtFallbackStart = File.Exists(Path.Combine(directory, "hardware-attempt-stale.m4s"));
                }
            }
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
            var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start the deterministic CMAF encoder.");
            if (hardwareProbe)
            {
                _hardwareProbeExits.Enqueue(TestProcessSupport.ObserveExit(process));
                _hardwareProbeStarted.TrySetResult();
                return process;
            }
            _encoders.Enqueue((Process.GetProcessById(process.Id), directory));
            if (!HoldReadiness && (!FailHardwareInitialization || request.Arguments.Contains("libx264")))
            {
                PublishReadiness(directory);
            }
            _encoderStarted.TrySetResult();
            if (_encoders.Count == 2) _secondEncoderStarted.TrySetResult();
            return process;
        }

        private ResolvedStreamingRoute Route(string channel)
        {
            var physical = PhysicalRuntime;
            physical.Snapshot.Returns(new PhysicalDeviceSnapshot { Id = PhysicalId, Kind = _sourceKind, Name = "Source", Capacity = new PhysicalTunerCapacity(2) });
            var source = new SourceChannelId(PhysicalId, channel);
            var acquisition = new StreamAcquisitionDescriptor(PhysicalId, new PhysicalAcquisitionKey(source, TuneKey), new PhysicalTunerCapacity(2));
            if (_playbackMultiplexer is null)
            {
                typeof(StreamAcquisitionDescriptor).GetProperty("Runtime", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(acquisition, physical);
            }
            var candidate = new ResolvedStreamingCandidate
            {
                PhysicalDevice = physical,
                SourceChannelId = source,
                Acquisition = acquisition,
                PhysicalProfile = Settings.Streaming.PhysicalDefaults,
                SourceMetadata = ProtectedContent
                    ? new Dictionary<string, string> { ["drm"] = bool.TrueString }
                    : AudioHint is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["audioCodec"] = AudioHint },
                DiagnosticUri = DiagnosticUri ?? new Uri($"http://source.invalid/auto/v{channel}")
            };
            return new ResolvedStreamingRoute
            {
                VirtualDevice = Assert.Single(Settings.Streaming.VirtualDevices),
                PhysicalDevice = physical,
                SourceChannelId = source,
                SourceCandidates = [source],
                Candidates = [candidate],
                Acquisition = acquisition,
                PhysicalProfile = candidate.PhysicalProfile,
                VirtualProfile = Settings.Streaming.VirtualDefaults,
                DiagnosticUri = candidate.DiagnosticUri
            };
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            foreach (var cancellation in _cancellations)
            {
                cancellation.Cancel();
            }
            try
            {
                try
                {
                    await Task.WhenAll(_starts).WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.WhenAll(_serviceStarts).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException) when (_cancellations.All(cancellation => cancellation.IsCancellationRequested))
                {
                }
            }
            finally
            {
                await Outputs.DisposeAsync();
                if (_playback is not null)
                {
                    await _playback.DisposeAsync();
                }
                await Task.WhenAll(_outputCleanups).WaitAsync(TimeSpan.FromSeconds(30));
                await Task.WhenAll(_hardwareProbeExits).WaitAsync(TimeSpan.FromSeconds(30));
                foreach (var encoder in _encoders)
                {
                    if (!encoder.Observer.HasExited)
                    {
                        encoder.Observer.Kill(entireProcessTree: true);
                    }
                    await encoder.Observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    encoder.Observer.Dispose();
                }
                await WaitUntilAsync(() => ActiveInputs == 0);
                foreach (var cancellation in _cancellations)
                {
                    cancellation.Dispose();
                }
                _diagnosticClient.Dispose();
                _root.Delete(recursive: true);
            }
        }
    }

    private sealed class UnavailableDiagnostics : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("No live tuner diagnostics are used by this test."));
    }

    private sealed class LogicalClock : TimeProvider
    {
        private long _timestamp;

        /// <inheritdoc />
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <inheritdoc />
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        /// <summary>Advances logical elapsed time while retaining the standard timer scheduler.</summary>
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
    }

    private sealed class FailingDiagnosticLogger(ILogger<ManagementPlaybackService> inner, LogLevel failureLevel) : ILogger<ManagementPlaybackService>
    {
        /// <summary>Gets the deterministic signal that diagnostic delivery failed.</summary>
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == failureLevel && state is IEnumerable<KeyValuePair<string, object?>> values &&
                values.Any(pair => pair.Key == (failureLevel == LogLevel.Debug ? "Line" : "ProcessExitCode")))
            {
                Failed.TrySetResult();
                throw new IOException("Synthetic diagnostic delivery failure.");
            }
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    private sealed class BlockingInput(Action? disposed = null, Task<Exception?>? completion = null) : Stream, IStreamProducerCorrelation
    {
        private int _disposed;

        /// <inheritdoc />
        public string ProducerNodeId => "effective-producer";

        /// <inheritdoc />
        public override bool CanRead => true;
        /// <inheritdoc />
        public override bool CanSeek => false;
        /// <inheritdoc />
        public override bool CanWrite => false;
        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        /// <inheritdoc />
        public override void Flush() => throw new NotSupportedException();
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <inheritdoc />
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (completion is null)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            else if (await completion.WaitAsync(cancellationToken) is { } failure)
            {
                throw failure;
            }
            return 0;
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                disposed?.Invoke();
            }
            base.Dispose(disposing);
        }
    }
}
