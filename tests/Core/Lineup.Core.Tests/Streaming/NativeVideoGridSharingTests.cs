using System.Collections.Concurrent;
using System.Diagnostics;
using Lineup.Core.Streaming.FFmpeg;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lineup.Core.Tests.Streaming;

/// <summary>Exercises real grid decoders over retained Core sources without providers, networking or physical sources.</summary>
public sealed class NativeVideoGridSharingTests(ITestOutputHelper output)
{
    /// <summary>Verifies reordered simultaneous and retained grids reuse sources without interrupting the existing viewer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingAndWarmGrids_ReuseSourcesWithoutInterruptingPlayback(bool hardware)
    {
        // Arrange
        var executable = Environment.GetEnvironmentVariable("LINEUP_TEST_GRID_FFMPEG");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(executable), "Set LINEUP_TEST_GRID_FFMPEG for synthetic shared-grid certification.");
        Assert.True(File.Exists(executable));
        var encoder = HardwareVideoEncoder.Software;
        if (hardware)
        {
            var name = Environment.GetEnvironmentVariable("LINEUP_TEST_GRID_ENCODER");
            Assert.SkipWhen(string.IsNullOrWhiteSpace(name), "Set LINEUP_TEST_GRID_ENCODER to certify overlapping grids on an installed GPU.");
            Assert.True(Enum.TryParse(name, true, out encoder) && Enum.IsDefined(encoder) && encoder != HardwareVideoEncoder.Software);
        }
        var logger = new DiagnosticLogger(output);
        var factory = new Factory(executable!);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(120));
        var device = new Device(factory, logger);
        var graph = new StreamingSessionGraph(new PhysicalCapacityLeaseRegistry(), logger, TimeProvider.System, null,
            sourceKeepWarmPeriod: () => TimeSpan.FromSeconds(30));
        var sources = Enumerable.Range(0, 7).Select(index => $"source-{index}").ToArray();
        var drains = new List<Task>();
        var continuedPlayback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observeContinuedPlayback = 0;
        try
        {
            await using var first = await OpenAsync("first", sources);
            drains.Add(DrainAsync(first.Stream, _ =>
            {
                if (Volatile.Read(ref observeContinuedPlayback) != 0)
                {
                    continuedPlayback.TrySetResult();
                }
            }));

            // Act
            await using var second = await OpenAsync("second", sources.Reverse().ToArray());
            drains.Add(DrainAsync(second.Stream, _ => { }));
            Volatile.Write(ref observeContinuedPlayback, 1);
            await continuedPlayback.Task.WaitAsync(lifetime.Token);
            var overlapping = graph.GetDiagnostics();
            await first.DisposeAsync();
            await second.DisposeAsync();
            await using var third = await OpenAsync("third", sources);
            var transport = await CaptureAsync(third.Stream, lifetime.Token);
            await third.DisposeAsync();
            var pixels = await DecodeAsync(factory, transport, lifetime.Token);

            // Assert
            Assert.All(device.Opened, pair => Assert.Equal(1, pair.Value));
            Assert.Equal(7, device.Opened.Count);
            Assert.Equal(7, Assert.Single(overlapping.Capacity).ActiveAcquisitions);
            Assert.Equal(2, overlapping.Nodes.Count(node => node.Kind == "composition"));
            Assert.Equal(0, graph.GetDiagnostics().BufferEvictions);
            Assert.True(pixels[(270 * 1920 + 480) * 3] > 220);
            Assert.All(drains, drain => Assert.False(drain.IsFaulted));
        }
        finally
        {
            lifetime.Cancel();
            await graph.StopAsync(TestContext.Current.CancellationToken);
            foreach (var drain in drains)
            {
                try
                {
                    await drain;
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                }
                catch (IOException) when (lifetime.IsCancellationRequested)
                {
                }
            }
            await factory.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        async Task<IStreamSessionLease> OpenAsync(string key, string[] members)
        {
            PhysicalCompositionTile[] tiles =
            [
                new(members[0], 0, 0, .5, .5), new(members[1], .5, 0, .5, .5), new(members[2], 0, .5, .5, .5),
                new(members[3], .5, .5, .25, .25), new(members[4], .75, .5, .25, .25),
                new(members[5], .5, .75, .25, .25), new(members[6], .75, .75, .25, .25)
            ];
            var request = new PhysicalStreamRequest { ChannelId = new(device.Snapshot.Id, key) };
            var descriptor = new StreamAcquisitionDescriptor(device.Snapshot.Id, PhysicalAcquisitionKey.Create(request), device.Snapshot.Capacity)
            {
                Runtime = device,
                CompositionEncoding = new() { Encoder = encoder, AllowSoftwareFallback = false },
                Composition = new()
                {
                    ChannelId = request.ChannelId,
                    Revision = string.Join(",", members),
                    Inputs = members.Select(source => new PhysicalCompositionInput(new PhysicalStreamRequest { ChannelId = new(device.Snapshot.Id, source) }, true)).ToArray(),
                    Tiles = tiles
                }
            };
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(20));
            var timer = Stopwatch.StartNew();
            var lease = await graph.AcquireAsync(descriptor, _ => throw new InvalidOperationException("The graph must orchestrate sources."), startup.Token);
            output.WriteLine($"{key} startup: {timer.Elapsed.TotalMilliseconds:F0} ms");
            return lease;
        }

        async Task DrainAsync(Stream stream, Action<int> received)
        {
            var buffer = new byte[65536];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, lifetime.Token);
                if (count == 0)
                {
                    return;
                }
                received(count);
            }
        }
    }

    private static async Task<byte[]> CaptureAsync(Stream stream, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var captured = new MemoryStream();
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                var count = await stream.ReadAsync(buffer, deadline.Token);
                Assert.NotEqual(0, count);
                captured.Write(buffer, 0, count);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return captured.ToArray();
        }
    }

    private static async Task<byte[]> DecodeAsync(Factory factory, byte[] transport, CancellationToken token)
    {
        await using var input = new MemoryStream(transport);
        await using var decoder = await new FfmpegStreamTransform(
            ["-hide_banner", "-loglevel", "error", "-threads", "1", "-i", "pipe:0", "-map", "0:v:0", "-pix_fmt", "rgb24", "-threads:v", "1", "-f", "rawvideo", "pipe:1"],
            factory, NullLogger.Instance, "synthetic grid verification").StartAsync(input, token);
        var pixels = new byte[1920 * 1080 * 3];
        var frames = 0;
        while (await decoder.Stream.ReadAsync(pixels.AsMemory(0, 1), token) != 0)
        {
            await decoder.Stream.ReadExactlyAsync(pixels.AsMemory(1), token);
            frames++;
        }
        Assert.True(frames > 0);
        return pixels;
    }

    private sealed class Device(Factory factory, DiagnosticLogger logger) : IPhysicalTunerDevice, IPhysicalStreamCompositionCapability, IPhysicalStreamRetentionCapability
    {
        /// <inheritdoc />
        public PhysicalDeviceSnapshot Snapshot { get; } = new() { Id = PhysicalDeviceId.New(), Name = "Synthetic", Kind = "synthetic", Capacity = new(7) };
        /// <summary>Gets physical acquisition counts independently of compositor starts.</summary>
        public ConcurrentDictionary<string, int> Opened { get; } = new(StringComparer.Ordinal);
        /// <inheritdoc />
        public bool CanRetainSource(SourceChannelId channelId) => channelId.PhysicalDeviceId == Snapshot.Id;
        /// <inheritdoc />
        public Task<IReadOnlyList<PhysicalSourceChannel>> RefreshLineupAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PhysicalSourceChannel>>([]);
        /// <inheritdoc />
        public async ValueTask<IPhysicalStreamLease> OpenStreamAsync(PhysicalStreamRequest request, CancellationToken cancellationToken = default)
        {
            Opened.AddOrUpdate(request.ChannelId.ProviderKey, 1, (_, count) => count + 1);
            var color = request.ChannelId.ProviderKey == "source-0" ? "red" : "blue";
            return new Lease(await new FfmpegStreamTransform(
                ["-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", $"color=c={color}:s=1280x720:r=15",
                    "-an", "-c:v", "libx264", "-threads", "1", "-preset", "ultrafast", "-tune", "zerolatency", "-g", "15",
                    "-bsf:v", "dump_extra=freq=all", "-f", "mpegts", "pipe:1"], factory, logger, "synthetic source").StartAsync(Stream.Null, cancellationToken));
        }
        /// <inheritdoc />
        public Task<PhysicalStreamComposition?> ResolveCompositionAsync(PhysicalStreamRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Tests supply immutable plans directly.");
        /// <inheritdoc />
        public async ValueTask<IPhysicalStreamLease> OpenCompositionAsync(
            PhysicalStreamComposition composition, Func<PhysicalStreamRequest, CancellationToken, ValueTask<IPhysicalStreamLease>> acquireInput,
            HardwareEncodingSettings encoding, CancellationToken cancellationToken) =>
            new Lease(await new VideoGridCompositor(factory, logger).OpenAsync(composition, acquireInput, encoding, (_, _) => { }, cancellationToken));
    }

    private sealed class Lease(IMediaStreamLease source) : IPhysicalStreamLease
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
        private readonly ConcurrentBag<Task> _exits = [];
        /// <inheritdoc />
        public Process Start(MediaProcessRequest request)
        {
            var process = new MediaProcessFactory().Start(request with { FileName = executable });
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => exited.TrySetResult();
            if (process.HasExited)
            {
                exited.TrySetResult();
            }
            _exits.Add(exited.Task);
            return process;
        }
        /// <summary>Observes original exit signals after their owning leases have stopped the processes.</summary>
        public Task WaitForExitAsync(CancellationToken token) => Task.WhenAll(_exits).WaitAsync(token);
    }

    private sealed class DiagnosticLogger(ITestOutputHelper output) : Microsoft.Extensions.Logging.ILogger<StreamingSessionGraph>
    {
        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        /// <inheritdoc />
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;
        /// <inheritdoc />
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                output.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {formatter(state, exception)} {exception}");
            }
        }
    }
}
