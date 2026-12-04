using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Certifies synthetic grid pixels, stale-input isolation, output shape and bounded process ownership without cameras or networking.</summary>
public sealed class NativeCameraGridTests(ITestOutputHelper output)
{
    /// <summary>Measures real decoder/encoder working sets and verifies the declared output contract for small and seven-camera walls.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task NativeGrid_EncodesDeclaredVideoProfile_AndReportsResourceCost(int cameraCount)
    {
        // Arrange
        var executable = Executable();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(90));
        var factory = new Factory(executable);
        var id = PhysicalDeviceId.New();
        var keys = Enumerable.Range(0, cameraCount).Select(index => $"camera-{index}").ToArray();
        var plan = Plan(id, cameraCount, keys);
        var compositor = new VideoGridCompositor(factory, NullLogger.Instance);
        var started = Stopwatch.StartNew();
        await using var grid = await compositor.OpenAsync(plan, AcquireAsync, new(), (_, _) => { }, lifetime.Token);
        var startupMilliseconds = started.Elapsed.TotalMilliseconds;
        factory.Measure();
        using var host = Process.GetCurrentProcess();
        var hostCpu = host.TotalProcessorTime;
        var timer = Stopwatch.StartNew();

        // Act
        var transport = await CaptureAsync(grid.Stream, TimeSpan.FromSeconds(3), lifetime.Token);
        var elapsed = timer.Elapsed.TotalSeconds;
        var after = factory.Measure();
        host.Refresh();
        var hostCpuCores = (host.TotalProcessorTime - hostCpu).TotalSeconds / elapsed;
        await using var probeInput = new MemoryStream(transport);
        var probe = await new MediaStreamProbe(NullLogger.Instance, factory).ProbeAsync("synthetic camera wall", probeInput, lifetime.Token);
        var pixels = await LastFrameAsync(factory, transport, lifetime.Token);

        // Assert
        var video = Assert.Single(probe.Tracks);
        Assert.Equal("h264", video.Codec);
        Assert.Equal(1920, video.Width);
        Assert.Equal(1080, video.Height);
        Assert.Equal(new MediaFrameRate(15, 1), video.FrameRate);
        Assert.Equal(1920 * 1080 * 3, pixels.Length);
        Assert.Equal(cameraCount, after.Decoders);
        Assert.Equal(1, after.Encoders);
        Assert.Contains(pixels, value => value != 0);
        var report = new
        {
            cameraCount,
            measurementVersion = 2,
            startupMilliseconds,
            measurementSeconds = elapsed,
            compositorWorkingSetMiB = after.WorkingSet / 1048576d,
            compositorHelperWorkingSetMiB = after.HelperWorkingSet / 1048576d,
            compositorAverageCpuCores = after.CpuCores,
            managedHostAverageCpuCores = hostCpuCores,
            boundedRawFrameBytes = plan.Tiles.Sum(tile => (long)(tile.Width * 1920) * (long)(tile.Height * 1080) * 3 * 2) + 1920L * 1080 * 3
        };
        output.WriteLine(JsonSerializer.Serialize(report));
        var reports = Environment.GetEnvironmentVariable("LINEUP_TEST_PROTECT_GRID_REPORTS");
        if (!string.IsNullOrWhiteSpace(reports))
        {
            Directory.CreateDirectory(reports);
            await File.WriteAllTextAsync(Path.Combine(reports, $"grid-{cameraCount}-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(report), lifetime.Token);
        }
        await grid.DisposeAsync();
        await factory.WaitForExitAsync(lifetime.Token);

        async ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest request, CancellationToken token) =>
            new PhysicalLease(await SyntheticCameraAsync(factory, request.ChannelId.ProviderKey == "camera-0" ? "red" : "blue", token));
    }

    /// <summary>Verifies a late-joining reader decodes the explicitly selected GPU's wall without a software fallback.</summary>
    [Fact]
    public async Task NativeGrid_Hardware_LateJoin_ProducesDecodableVideoWithoutSoftwareFallback()
    {
        // Arrange
        var executable = Executable();
        var name = Environment.GetEnvironmentVariable("LINEUP_TEST_PROTECT_GRID_ENCODER");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(name), "Set LINEUP_TEST_PROTECT_GRID_ENCODER to an available hardware encoder for synthetic GPU certification.");
        Assert.True(Enum.TryParse<HardwareVideoEncoder>(name, true, out var encoder) && Enum.IsDefined(encoder) && encoder != HardwareVideoEncoder.Software);
        var factory = new Factory(executable);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(90));
        var plan = Plan(PhysicalDeviceId.New(), 1, ["red"]);
        await using var grid = await new VideoGridCompositor(factory, NullLogger.Instance)
            .OpenAsync(plan, AcquireAsync, new() { Encoder = encoder, AllowSoftwareFallback = false }, (_, _) => { }, lifetime.Token);

        // Act
        var transport = await CaptureAsync(grid.Stream, TimeSpan.FromSeconds(4), lifetime.Token);
        var joinedTransport = transport[(transport.Length / 2 / 188 * 188)..];
        await using var input = new MemoryStream(joinedTransport);
        var probe = await new MediaStreamProbe(NullLogger.Instance, factory).ProbeAsync("synthetic GPU camera wall", input, lifetime.Token);
        var pixels = await LastFrameAsync(factory, joinedTransport, lifetime.Token);

        // Assert
        var video = Assert.Single(probe.Tracks);
        Assert.Equal("h264", video.Codec);
        Assert.Equal(1920, video.Width);
        Assert.Equal(1080, video.Height);
        Assert.Equal(new MediaFrameRate(15, 1), video.FrameRate);
        Assert.Equal(HardwareVideoEncodingPlanner.GetEncoderName(encoder), grid.VideoEncoding?.Encoder);
        Assert.False(grid.VideoEncoding?.SoftwareFallbackApplied);
        Assert.True(Pixel(pixels, 960, 540).Red > 220);
        await grid.DisposeAsync();
        await factory.WaitForExitAsync(lifetime.Token);

        async ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest request, CancellationToken token) =>
            new PhysicalLease(await SyntheticCameraAsync(factory, "red", token));
    }

    /// <summary>Verifies failed cameras visibly change to placeholders while other tiles continue, empty slots stay empty, and every owned process exits.</summary>
    [Fact]
    public async Task NativeGrid_FailedCamera_DoesNotFreezeOrStopHealthyTiles()
    {
        // Arrange
        var factory = new Factory(Executable());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(90));
        var id = PhysicalDeviceId.New();
        var plan = Plan(id, 4, ["red", "blue", "missing", null]);
        var degraded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = false;
        var sawHealthy = false;
        await using var grid = await new VideoGridCompositor(factory, NullLogger.Instance).OpenAsync(plan, AcquireAsync, new(), (active, _) =>
        {
            sawHealthy |= active == 2;
            if (sawHealthy && active == 1)
            {
                degraded.TrySetResult();
            }
        }, lifetime.Token);
        var initial = await CaptureAsync(grid.Stream, TimeSpan.FromSeconds(3), lifetime.Token);
        var first = await LastFrameAsync(factory, initial, lifetime.Token);

        // Act
        failed = true;
        factory.StopSyntheticCamera("red");
        await degraded.Task.WaitAsync(lifetime.Token);
        var changed = await CaptureAsync(grid.Stream, TimeSpan.FromSeconds(3), lifetime.Token);
        var last = await LastFrameAsync(factory, changed, lifetime.Token);

        // Assert
        Assert.True(Pixel(first, 480, 270).Red > 220);
        Assert.True(Pixel(first, 1440, 270).Blue > 220);
        Assert.InRange(Pixel(first, 480, 810).Red, 140, 210);
        Assert.InRange(Pixel(first, 1440, 810).Red, 0, 15);
        Assert.InRange(Pixel(last, 480, 270).Red, 140, 210);
        Assert.True(Pixel(last, 1440, 270).Blue > 220);
        await grid.DisposeAsync();
        await factory.WaitForExitAsync(lifetime.Token);

        async ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest request, CancellationToken token)
        {
            var key = request.ChannelId.ProviderKey;
            if (key == "missing" || key == "red" && failed)
            {
                throw new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.NoSignal, "source_no_signal", "Synthetic camera is offline.", true, id, request.ChannelId);
            }
            var source = await SyntheticCameraAsync(factory, key, token);
            return new PhysicalLease(source);
        }
    }

    /// <summary>Verifies a pending camera cannot delay the first playable wall and its tile recovers without replacing the healthy stream.</summary>
    [Fact]
    public async Task NativeGrid_PendingCamera_StartsWithPlaceholderAndJoinsTheRunningWall()
    {
        // Arrange
        var factory = new Factory(Executable());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(90));
        var plan = Plan(PhysicalDeviceId.New(), 2, ["red", "blue"]);
        var releaseBlue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bluePending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blueCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothHealthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IMediaStreamLease? grid = null;
        try
        {
            grid = await new VideoGridCompositor(factory, NullLogger.Instance).OpenAsync(plan, AcquireAsync, new(), (active, _) =>
            {
                if (active == 2)
                {
                    bothHealthy.TrySetResult();
                }
            }, lifetime.Token);
            await bluePending.Task.WaitAsync(lifetime.Token);

            // Act
            var initial = await CaptureAsync(grid.Stream, TimeSpan.FromSeconds(3), lifetime.Token);
            var first = await LastFrameAsync(factory, initial, lifetime.Token);

            // Assert
            Assert.False(releaseBlue.Task.IsCompleted);
            Assert.False(blueCanceled.Task.IsCompleted);
            Assert.True(Pixel(first, 480, 540).Red > 220);
            Assert.InRange(Pixel(first, 1440, 540).Red, 140, 210);

            // Act
            releaseBlue.TrySetResult();
            var changed = await CaptureAsync(grid.Stream, TimeSpan.FromSeconds(10), lifetime.Token);
            await bothHealthy.Task.WaitAsync(lifetime.Token);
            var last = await LastFrameAsync(factory, changed, lifetime.Token);

            // Assert
            Assert.True(Pixel(last, 480, 540).Red > 220);
            Assert.True(Pixel(last, 1440, 540).Blue > 220);
            Assert.Equal(1, factory.Measure().Encoders);
        }
        finally
        {
            await lifetime.CancelAsync();
            releaseBlue.TrySetResult();
            if (grid is not null)
            {
                await grid.DisposeAsync();
            }
            await factory.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        async ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest request, CancellationToken token)
        {
            var color = request.ChannelId.ProviderKey;
            if (color == "blue")
            {
                bluePending.TrySetResult();
                try
                {
                    await releaseBlue.Task.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    blueCanceled.TrySetResult();
                    throw;
                }
            }
            return new PhysicalLease(await SyntheticCameraAsync(factory, color, token));
        }
    }

    private static string Executable()
    {
        var executable = Environment.GetEnvironmentVariable("LINEUP_TEST_PROTECT_FFMPEG");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(executable), "Set LINEUP_TEST_PROTECT_FFMPEG to the pinned Jellyfin FFmpeg executable for synthetic grid certification.");
        Assert.True(File.Exists(executable));
        return executable!;
    }

    private static PhysicalStreamComposition Plan(PhysicalDeviceId id, int layout, string?[] cameras) => new()
    {
        ChannelId = new(id, "liveview:synthetic"),
        Revision = $"synthetic-{layout}",
        Inputs = cameras.OfType<string>().Distinct(StringComparer.Ordinal).Select(key =>
            new PhysicalCompositionInput(new PhysicalStreamRequest { ChannelId = new(id, key) }, key != "missing")).ToArray(),
        Tiles = ProtectGridLayouts.Get(layout).Select((tile, index) => tile with { SourceKey = cameras[index] }).ToArray()
    };

    private static ValueTask<IMediaStreamLease> SyntheticCameraAsync(Factory factory, string color, CancellationToken token) =>
        new FfmpegStreamTransform(["-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", $"color=c={color}:s=1280x720:r=15",
            "-an", "-c:v", "libx264", "-threads", "1", "-preset", "ultrafast", "-tune", "zerolatency", "-g", "15",
            "-f", "mpegts", "pipe:1"], factory, NullLogger.Instance, "synthetic camera").StartAsync(Stream.Null, token);

    private static async Task<byte[]> CaptureAsync(Stream stream, TimeSpan duration, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(duration);
        using var captured = new MemoryStream();
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(buffer, deadline.Token);
                if (count == 0)
                {
                    throw new EndOfStreamException("The grid stopped before the observation completed.");
                }
                captured.Write(buffer, 0, count);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return captured.ToArray();
        }
    }

    private static async Task<byte[]> LastFrameAsync(Factory factory, byte[] transport, CancellationToken token)
    {
        await using var input = new MemoryStream(transport);
        await using var decoded = await new FfmpegStreamTransform(
            ["-hide_banner", "-loglevel", "error", "-threads", "1", "-i", "pipe:0", "-map", "0:v:0", "-pix_fmt", "rgb24", "-threads:v", "1", "-f", "rawvideo", "pipe:1"],
            factory, NullLogger.Instance, "synthetic grid pixel verification").StartAsync(input, token);
        var frame = new byte[1920 * 1080 * 3];
        var count = 0;
        while (true)
        {
            var firstByte = await decoded.Stream.ReadAsync(frame.AsMemory(0, 1), token);
            if (firstByte == 0)
            {
                break;
            }
            await decoded.Stream.ReadExactlyAsync(frame.AsMemory(1), token);
            count++;
        }
        Assert.True(count > 0);
        return frame;
    }

    private static (byte Red, byte Blue) Pixel(byte[] pixels, int x, int y)
    {
        var offset = (y * 1920 + x) * 3;
        return (pixels[offset], pixels[offset + 2]);
    }

    private sealed class PhysicalLease(IMediaStreamLease source) : IPhysicalStreamLease
    {
        /// <inheritdoc />
        public Stream Stream => source.Stream;
        /// <inheritdoc />
        public string? ContentType => source.ContentType;
        /// <inheritdoc />
        public ValueTask DisposeAsync() => source.DisposeAsync();
    }

    private sealed class Factory(string executable) : IMediaProcessFactory
    {
        private readonly ConcurrentBag<(Process Process, string Role, Task Exit, IReadOnlyList<string> Arguments)> _processes = [];
        /// <inheritdoc />
        public Process Start(MediaProcessRequest request)
        {
            var path = request.FileName == "ffprobe" ? Path.Combine(Path.GetDirectoryName(executable)!, $"ffprobe{Path.GetExtension(executable)}") : executable;
            var process = new MediaProcessFactory().Start(request with { FileName = path });
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => exited.TrySetResult();
            if (process.HasExited)
            {
                exited.TrySetResult();
            }
            var role = request.Arguments.Contains("lavfi") ? "source" : request.Arguments.Contains("libx264") ? "encoder" : "decoder";
            _processes.Add((process, role, exited.Task, request.Arguments));
            return process;
        }
        /// <summary>Simulates a network camera failure by stopping only the selected owned synthetic source process.</summary>
        public void StopSyntheticCamera(string color) =>
            Assert.Single(_processes, entry => entry.Role == "source" && entry.Arguments.Any(argument => argument.StartsWith($"color=c={color}:", StringComparison.Ordinal)))
                .Process.Kill(entireProcessTree: true);
        /// <summary>Samples only the original, still-owned compositor process instances.</summary>
        public (long WorkingSet, long HelperWorkingSet, double? CpuCores, int Decoders, int Encoders) Measure()
        {
            var processes = _processes.Where(entry => entry.Role != "source" && !entry.Exit.IsCompleted).ToArray();
            var identities = processes.SelectMany(entry => OwnedMediaProcess.GetResourceIds(entry.Process)).ToHashSet(StringComparer.Ordinal);
            var helpers = processes.Select(entry => entry.Process.Id).ToHashSet();
            var samples = ProcessResourceRegistry.Local.Sample();
            var media = samples.Where(sample => identities.Contains(sample.Id)).ToArray();
            Assert.Equal(processes.Length, media.Length);
            Assert.All(media, sample => Assert.NotNull(sample.ResidentBytes));
            return (media.Sum(sample => sample.ResidentBytes!.Value), samples.Where(sample => helpers.Contains(sample.ProcessId)).Sum(sample => sample.ResidentBytes ?? 0),
                media.All(sample => sample.CpuPercent.HasValue) ? media.Sum(sample => sample.CpuPercent!.Value) / 100 : null,
                processes.Count(entry => entry.Role == "decoder"), processes.Count(entry => entry.Role == "encoder"));
        }
        /// <summary>Observes retained exit signals rather than reopening process IDs after disposal.</summary>
        public Task WaitForExitAsync(CancellationToken token) => Task.WhenAll(_processes.Select(entry => entry.Exit)).WaitAsync(token);
    }
}
