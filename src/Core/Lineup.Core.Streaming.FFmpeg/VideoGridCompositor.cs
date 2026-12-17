namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Produces a shared 1080p, 15 fps, video-only H.264 grid with independently supervised source inputs.</summary>
public sealed class VideoGridCompositor(IMediaProcessFactory processFactory, ILogger logger, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Starts the owned encoder after the first fresh decoded input, retaining only two decoded frames per distinct tile size.</summary>
    public async ValueTask<IMediaStreamLease> OpenAsync(
        PhysicalStreamComposition composition,
        Func<PhysicalStreamRequest, CancellationToken, ValueTask<IPhysicalStreamLease>> acquireInput,
        HardwareEncodingSettings encoding,
        Action<int, int> reportHealth,
        CancellationToken cancellationToken)
    {
        var inputs = composition.Inputs.ToDictionary(input => input.Request.ChannelId.ProviderKey, StringComparer.Ordinal);
        if (composition.Tiles.Count is < 1 or > 26 ||
            composition.Tiles.Any(tile => !Valid(tile) || tile.SourceKey is not null && !inputs.ContainsKey(tile.SourceKey)))
        {
            throw new ArgumentException("The video composition contains invalid tiles or undeclared inputs.", nameof(composition));
        }
        var canvas = new CanvasStream(_clock, reportHealth);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = composition.Tiles.Where(tile => tile.SourceKey is not null).Select(Pixels)
            .DistinctBy(tile => (tile.SourceKey, tile.Width, tile.Height))
            .Select(tile => new SourceFrame(tile.SourceKey!, tile.Width, tile.Height, _clock, firstFrame)).ToArray();
        var workers = frames.Select(frame => ReadInputAsync(frame, inputs[frame.SourceKey].Request, acquireInput, lifetime.Token)).ToArray();
        canvas.Configure(composition.Tiles.Select(tile =>
        {
            var rectangle = Pixels(tile);
            return (rectangle, frames.SingleOrDefault(frame => frame.SourceKey == rectangle.SourceKey && frame.Width == rectangle.Width && frame.Height == rectangle.Height));
        }).ToArray(), workers);
        IMediaStreamLease? encoder = null;
        try
        {
            await Task.WhenAny(firstFrame.Task, Task.WhenAll(frames.Select(frame => frame.Settled.Task))).WaitAsync(cancellationToken);
            foreach (var worker in workers.Where(worker => worker.IsFaulted))
            {
                await worker;
            }
            if (!frames.Any(frame => frame.HasFreshFrame))
            {
                var failure = frames.Select(frame => frame.Failure).OfType<PhysicalStreamAcquisitionException>()
                    .OrderBy(failure => failure.Retryable).FirstOrDefault(failure => failure.Category != PhysicalStreamFailureCategory.NoSignal);
                if (failure is not null)
                {
                    throw new PhysicalStreamAcquisitionException(failure.Category, failure.Code, failure.Message, failure.Retryable,
                        composition.ChannelId.PhysicalDeviceId, composition.ChannelId);
                }
                if (frames.Any(frame => frame.Failure?.Category != PhysicalStreamFailureCategory.NoSignal))
                {
                    throw new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.Unavailable, "source_unavailable",
                        "No composition input is delivering fresh video.", true, composition.ChannelId.PhysicalDeviceId, composition.ChannelId);
                }
                throw new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.NoSignal, "source_no_signal",
                    "All composition inputs are unavailable; no video grid was started.", true, composition.ChannelId.PhysicalDeviceId, composition.ChannelId);
            }
            IReadOnlyList<string> software =
            [
                "-hide_banner", "-loglevel", "warning", "-filter_threads", "1",
                "-f", "rawvideo", "-pixel_format", "rgb24", "-video_size", "1920x1080", "-framerate", "15", "-i", "pipe:0",
                "-an", "-c:v:0", "libx264", "-threads:v:0", "2", "-preset", "veryfast", "-tune", "zerolatency", "-crf", "23",
                "-pix_fmt:v:0", "yuv420p", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0",
                "-bsf:v:0", "dump_extra=freq=all", "-mpegts_flags", "+resend_headers", "-f", "mpegts", "pipe:1"
            ];
            var arguments = HardwareVideoEncodingPlanner.Apply(software, encoding).ToList();
            if (encoding.Encoder == HardwareVideoEncoder.Amf)
            {
                // AMF does not emit periodic IDRs for a static wall from -g alone.
                arguments.InsertRange(arguments.IndexOf("-mpegts_flags"), ["-force_key_frames:v:0", "expr:gte(t,n_forced*2)"]);
            }
            encoder = await new FfmpegStreamTransform(arguments, processFactory, logger,
                "video grid", encoding, software, timeProvider: _clock).StartAsync(canvas, lifetime.Token, canvas.RestartFrame);
            return new GridLease(encoder, canvas, lifetime, workers, frames);
        }
        catch
        {
            lifetime.Cancel();
            try
            {
                if (encoder is not null)
                {
                    await encoder.DisposeAsync();
                }
                await Task.WhenAll(workers);
            }
            finally
            {
                canvas.Dispose();
                lifetime.Dispose();
            }
            throw;
        }
    }

    private async Task ReadInputAsync(
        SourceFrame frame,
        PhysicalStreamRequest request,
        Func<PhysicalStreamRequest, CancellationToken, ValueTask<IPhysicalStreamLease>> acquire,
        CancellationToken cancellationToken)
    {
        var failures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using var startupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20), _clock);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, startupDeadline.Token);
                    await using var input = await acquire(request, attempt.Token);
                    await using var decoder = await new FfmpegStreamTransform(
                        ["-hide_banner", "-loglevel", "error", "-filter_threads", "1", "-threads", "1", "-scan_all_pmts", "0", "-i", "pipe:0",
                            "-map", "0:v:0", "-an", "-vf", $"fps=15,scale={frame.Width}:{frame.Height}:force_original_aspect_ratio=decrease," +
                            $"pad={frame.Width}:{frame.Height}:(ow-iw)/2:(oh-ih)/2,format=rgb24",
                            "-threads:v", "1", "-f", "rawvideo", "pipe:1"], processFactory, logger, "video grid input")
                        .StartAsync(input.Stream, attempt.Token);
                    frame.Resources = decoder.ResourceIds;
                    var firstFrame = true;
                    while (true)
                    {
                        using var deadline = new CancellationTokenSource(firstFrame ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(5), _clock);
                        using var read = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, deadline.Token);
                        await decoder.Stream.ReadExactlyAsync(frame.Pending, read.Token);
                        frame.Publish();
                        startupDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                        firstFrame = false;
                        failures = 0;
                        frame.Settled.TrySetResult();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    frame.Failure = new(PhysicalStreamFailureCategory.Unavailable, "source_acquisition_timeout",
                        "A composition input exceeded its startup or frame deadline.", true, request.ChannelId.PhysicalDeviceId, request.ChannelId);
                    logger.LogWarning("A video grid input exceeded its startup or frame deadline; its tile is unavailable.");
                }
                catch (PhysicalStreamAcquisitionException exception)
                {
                    frame.Failure = exception;
                    logger.LogWarning("A video grid input failed ({FailureCode}); retryable: {Retryable}; its tile is unavailable.", exception.Code, exception.Retryable);
                    if (!exception.Retryable)
                    {
                        return;
                    }
                }
                catch (Exception exception) when (exception is IOException or MediaProcessException or TimeoutException)
                {
                    frame.Failure = new(PhysicalStreamFailureCategory.Error, "source_processing_failed",
                        "A composition input could not deliver decoded video.", true, request.ChannelId.PhysicalDeviceId, request.ChannelId);
                    logger.LogWarning("A video grid input failed ({FailureType}); its tile is unavailable and will reconnect.", exception.GetType().Name);
                }
                finally
                {
                    frame.Unavailable();
                    frame.Settled.TrySetResult();
                }
                failures = Math.Min(4, failures + 1);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 5 * (1 << (failures - 1)))), _clock, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            frame.Settled.TrySetResult();
        }
    }

    private static bool Valid(PhysicalCompositionTile tile) =>
        double.IsFinite(tile.X) && double.IsFinite(tile.Y) && double.IsFinite(tile.Width) && double.IsFinite(tile.Height) &&
        tile.X >= 0 && tile.Y >= 0 && tile.Width > 0 && tile.Height > 0 && tile.X + tile.Width <= 1.000001 && tile.Y + tile.Height <= 1.000001;

    private static PixelTile Pixels(PhysicalCompositionTile tile)
    {
        var left = (int)Math.Round(tile.X * 1920 / 2) * 2;
        var top = (int)Math.Round(tile.Y * 1080 / 2) * 2;
        return new(tile.SourceKey, left, top, (int)Math.Round((tile.X + tile.Width) * 1920 / 2) * 2 - left,
            (int)Math.Round((tile.Y + tile.Height) * 1080 / 2) * 2 - top);
    }

    private sealed record PixelTile(string? SourceKey, int X, int Y, int Width, int Height);

    private sealed class SourceFrame(string sourceKey, int width, int height, TimeProvider clock, TaskCompletionSource firstFrame)
    {
        private readonly object _gate = new();
        private byte[] _latest = new byte[width * height * 3];
        private long? _published;

        /// <summary>Gets the input's provider key.</summary>
        public string SourceKey { get; } = sourceKey;
        /// <summary>Gets the decoded width.</summary>
        public int Width { get; } = width;
        /// <summary>Gets the decoded height.</summary>
        public int Height { get; } = height;
        /// <summary>Gets the one in-flight frame buffer.</summary>
        public byte[] Pending { get; private set; } = new byte[width * height * 3];
        /// <summary>Gets completion of the first acquisition attempt.</summary>
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Gets or sets the decoder's process identities.</summary>
        public IReadOnlyList<string> Resources { get; set; } = [];
        /// <summary>Gets or sets the structured failure from the latest input attempt.</summary>
        public PhysicalStreamAcquisitionException? Failure { get; set; }
        /// <summary>Gets whether the latest frame is still within its freshness deadline.</summary>
        public bool HasFreshFrame { get { lock (_gate) { return Fresh; } } }
        private bool Fresh => _published is long timestamp && clock.GetElapsedTime(timestamp) <= TimeSpan.FromSeconds(3);

        /// <summary>Publishes one complete frame atomically without growing a queue.</summary>
        public void Publish()
        {
            lock (_gate)
            {
                (_latest, Pending) = (Pending, _latest);
                _published = clock.GetTimestamp();
                Failure = null;
            }
            firstFrame.TrySetResult();
        }

        /// <summary>Invalidates a failed decoder immediately instead of presenting frozen footage as live.</summary>
        public void Unavailable()
        {
            lock (_gate)
            {
                _published = null;
                Resources = [];
            }
        }

        /// <summary>Copies only a complete fresh frame to its exact, already scaled rectangle.</summary>
        public bool CopyTo(byte[] destination, PixelTile tile)
        {
            lock (_gate)
            {
                if (!Fresh)
                {
                    return false;
                }
                for (var y = 0; y < Height; y++)
                {
                    Buffer.BlockCopy(_latest, y * Width * 3, destination, ((tile.Y + y) * 1920 + tile.X) * 3, Width * 3);
                }
                return true;
            }
        }
    }

    private sealed class GridLease(
        IMediaStreamLease encoder, CanvasStream canvas, CancellationTokenSource lifetime, Task[] workers, SourceFrame[] frames) : IMediaStreamLease
    {
        private int _disposed;
        /// <inheritdoc />
        public Stream Stream => encoder.Stream;
        /// <inheritdoc />
        public string? ContentType => encoder.ContentType;
        /// <inheritdoc />
        public VideoEncodingSnapshot? VideoEncoding => encoder.VideoEncoding;
        /// <inheritdoc />
        public StreamProcessingSnapshot Processing { get; } = new(StreamTransportOperation.Remux,
            [new(MediaTrackType.Video, "rawvideo", "h264", null, null, 1920, 1080, null, null, null)])
        {
            VideoKnown = true,
            AudioKnown = true
        };
        /// <inheritdoc />
        public IReadOnlyList<string> ResourceIds => encoder.ResourceIds.Concat(frames.SelectMany(frame => frame.Resources)).Distinct(StringComparer.Ordinal).ToArray();
        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            lifetime.Cancel();
            try
            {
                await encoder.DisposeAsync();
            }
            finally
            {
                try
                {
                    await Task.WhenAll(workers);
                }
                finally
                {
                    canvas.Dispose();
                    lifetime.Dispose();
                }
            }
        }
    }

    private sealed class CanvasStream(TimeProvider clock, Action<int, int> reportHealth) : Stream
    {
        private readonly byte[] _frame = new byte[1920 * 1080 * 3];
        private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(1d / 15), clock);
        private readonly HashSet<string> _healthySources = new(StringComparer.Ordinal);
        private (PixelTile Tile, SourceFrame? Frame)[] _tiles = [];
        private Task[] _workers = [];
        private int _sourceCount;
        private int _position;
        private int _healthy = -1;

        /// <summary>Attaches the immutable tile plan and its supervised workers before encoding starts.</summary>
        public void Configure((PixelTile Tile, SourceFrame? Frame)[] tiles, Task[] workers)
        {
            _tiles = tiles;
            _workers = workers;
            _sourceCount = tiles.Select(tile => tile.Tile.SourceKey).OfType<string>().Distinct(StringComparer.Ordinal).Count();
            _healthySources.EnsureCapacity(_sourceCount);
        }

        /// <summary>Discards the partial raw frame after the preceding encoder's input pump has stopped.</summary>
        public void RestartFrame() => _position = 0;

        /// <inheritdoc />
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }
            if (_position == 0)
            {
                if (!await _timer.WaitForNextTickAsync(cancellationToken))
                {
                    return 0;
                }
                foreach (var worker in _workers)
                {
                    if (worker.IsFaulted)
                    {
                        await worker;
                    }
                }
                Array.Clear(_frame);
                _healthySources.Clear();
                foreach (var (tile, frame) in _tiles)
                {
                    if (frame is not null && frame.CopyTo(_frame, tile))
                    {
                        _healthySources.Add(frame.SourceKey);
                    }
                    else if (tile.SourceKey is not null)
                    {
                        DrawUnavailable(tile);
                    }
                }
                if (_healthySources.Count != _healthy)
                {
                    _healthy = _healthySources.Count;
                    reportHealth(_healthy, _sourceCount);
                }
            }
            var length = Math.Min(buffer.Length, _frame.Length - _position);
            _frame.AsMemory(_position, length).CopyTo(buffer);
            _position = (_position + length) % _frame.Length;
            return length;
        }

        private void DrawUnavailable(PixelTile tile)
        {
            for (var y = 0; y < tile.Height; y++)
            {
                for (var x = 0; x < tile.Width; x++)
                {
                    var position = ((tile.Y + y) * 1920 + tile.X + x) * 3;
                    _frame[position] = (byte)(Math.Abs(x * tile.Height - y * tile.Width) < tile.Width * 4 ||
                        Math.Abs((tile.Width - 1 - x) * tile.Height - y * tile.Width) < tile.Width * 4 ? 180 : 30);
                }
            }
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
            }
            base.Dispose(disposing);
        }
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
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
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
