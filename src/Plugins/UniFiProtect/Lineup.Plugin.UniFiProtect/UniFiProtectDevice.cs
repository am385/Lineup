using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Plugin.UniFiProtect;

/// <summary>One local console's camera lineup and finite, Core-shared stream acquisitions.</summary>
internal sealed class UniFiProtectDevice(
    PhysicalDeviceId id,
    string name,
    UniFiProtectConfiguration configuration,
    string version,
    UniFiProtectClient client,
    ProtectChannelNumbers numbers,
    NetworkStreamAcquisition media,
    VideoGridCompositor? compositor = null) : IPhysicalTunerDevice, IPhysicalDeviceStatusCapability, IPhysicalDeviceInformationCapability,
        IPhysicalStreamDiagnosticCapability, IPhysicalStreamCompositionCapability, IPhysicalStreamRetentionCapability, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Receiver> _receivers = [];
    private readonly Dictionary<Guid, string> _compositionHealth = [];
    private readonly CancellationTokenSource _shutdown = new();
    private IReadOnlyDictionary<string, ProtectCamera> _cameras = new Dictionary<string, ProtectCamera>(StringComparer.Ordinal);
    private bool _disposed;

    /// <inheritdoc />
    public PhysicalDeviceSnapshot Snapshot { get; } = new() { Id = id, Name = name, Kind = UniFiProtectDriver.DriverKind, Capacity = new(configuration.MaximumStreams) };

    /// <inheritdoc />
    public bool CanRetainSource(SourceChannelId channelId) =>
        channelId.PhysicalDeviceId == id && !channelId.ProviderKey.StartsWith("liveview:", StringComparison.Ordinal) &&
        Volatile.Read(ref _cameras).ContainsKey(channelId.ProviderKey);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PhysicalSourceChannel>> RefreshLineupAsync(CancellationToken cancellationToken = default)
    {
        var cameras = await client.GetCamerasAsync(cancellationToken);
        var assigned = await numbers.AssignAsync(id, cameras.Select(camera => camera.Id), configuration.StartingChannelNumber, cancellationToken);
        var views = configuration.EnableLiveViews ? await client.GetLiveViewsAsync(cancellationToken) : [];
        var viewNumbers = configuration.EnableLiveViews
            ? await numbers.AssignAsync(id, views.Select(view => view.Id), configuration.LiveViewMajorChannelNumber!.Value, cancellationToken, liveViews: true)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        Volatile.Write(ref _cameras, cameras.ToDictionary(camera => camera.Id, StringComparer.Ordinal));
        return cameras.Select(camera => new PhysicalSourceChannel
        {
            Id = new SourceChannelId(id, camera.Id),
            ProviderName = camera.Name,
            ProviderNumber = assigned[camera.Id]
        }).Concat(views.Select(view => new PhysicalSourceChannel
        {
            Id = new SourceChannelId(id, $"liveview:{view.Id}"),
            ProviderName = view.Name,
            ProviderNumber = viewNumbers[view.Id],
            Metadata = new Dictionary<string, string> { ["sourceType"] = "liveview", ["layout"] = view.Layout.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        })).ToArray();
    }

    /// <inheritdoc />
    public async Task<PhysicalStreamComposition?> ResolveCompositionAsync(PhysicalStreamRequest request, CancellationToken cancellationToken)
    {
        if (!request.ChannelId.ProviderKey.StartsWith("liveview:", StringComparison.Ordinal))
        {
            return null;
        }
        if (!configuration.EnableLiveViews || request.ChannelId.PhysicalDeviceId != id)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.NotFound, "source_not_found", "Protect Live Views are not enabled for this device.");
        }
        try
        {
            var viewId = request.ChannelId.ProviderKey["liveview:".Length..];
            var view = await client.GetLiveViewAsync(viewId, cancellationToken);
            if (!string.Equals(view.Id, viewId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Protect returned a different Live View identity.");
            }
            var cameras = await client.GetCamerasAsync(cancellationToken);
            Volatile.Write(ref _cameras, cameras.ToDictionary(camera => camera.Id, StringComparer.Ordinal));
            return view.Compose(id, cameras);
        }
        catch (UnauthorizedAccessException)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.InvalidInput, "protect_authorization_failed", "Protect denied access to the selected Live View.");
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.InvalidInput, "protect_liveview_configuration", exception.Message);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException)
        {
            if (exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
            {
                throw Failure(request.ChannelId, PhysicalStreamFailureCategory.Unavailable, "protect_rate_limited", exception.Message);
            }
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.Unavailable, "source_unavailable", "Protect could not refresh the selected Live View.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<IPhysicalStreamLease> OpenCompositionAsync(
        PhysicalStreamComposition composition,
        Func<PhysicalStreamRequest, CancellationToken, ValueTask<IPhysicalStreamLease>> acquireInput,
        HardwareEncodingSettings encoding,
        CancellationToken cancellationToken)
    {
        var key = Guid.NewGuid();
        void Health(int active, int total)
        {
            lock (_gate)
            {
                _compositionHealth[key] = $"{composition.DisplayName ?? composition.ChannelId.ProviderKey}: {active}/{total} cameras delivering fresh video; signal is reported per camera.";
            }
        }
        void ReleaseComposition()
        {
            lock (_gate)
            {
                _compositionHealth.Remove(key);
            }
        }
        try
        {
            var activeCompositor = compositor ?? throw new InvalidOperationException("The camera grid compositor is not configured.");
            var output = await activeCompositor.OpenAsync(composition, acquireInput, encoding, Health, cancellationToken);
            return new PhysicalLease(output, ReleaseComposition, () => Health(0, composition.Inputs.Count));
        }
        catch
        {
            ReleaseComposition();
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IPhysicalStreamLease> OpenStreamAsync(PhysicalStreamRequest request, CancellationToken cancellationToken = default)
    {
        if (request.ChannelId.PhysicalDeviceId != id || !Volatile.Read(ref _cameras).ContainsKey(request.ChannelId.ProviderKey))
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.NotFound, "source_not_found", "The requested Protect camera is not in this device's lineup.");
        }
        var receiver = new Receiver(request.ChannelId);
        int index;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_receivers.Count >= configuration.MaximumStreams)
            {
                throw Failure(request.ChannelId, PhysicalStreamFailureCategory.Capacity, "source_capacity_exceeded", "The configured Protect source stream limit has been reached.");
            }
            index = 0;
            while (_receivers.ContainsKey(index))
            {
                index++;
            }
            _receivers.Add(index, receiver);
        }
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(45));
        IMediaStreamLease? acquired = null;
        try
        {
            var cameras = await client.GetCamerasAsync(startup.Token);
            var camera = cameras.SingleOrDefault(camera => camera.Id == request.ChannelId.ProviderKey);
            if (camera is null || camera.State != "CONNECTED")
            {
                throw Failure(request.ChannelId, PhysicalStreamFailureCategory.NoSignal, "source_no_signal", "The Protect camera is disconnected or unavailable.");
            }
            for (var attempt = 0; acquired is null; attempt++)
            {
                var uri = await client.GetStreamAsync(camera.Id, startup.Token);
                try
                {
                    acquired = await media.OpenAsync(CreateAcquisitionRequest(uri, configuration.CertificateAuthorityFile, configuration.SkipCertificateValidation), startup.Token);
                }
                catch (MediaProcessException) when (attempt == 0)
                {
                    // A console can rotate a token between retrieval and connection. Refetch once under the configured creation policy.
                }
            }
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                receiver.Streaming = true;
            }
            return new PhysicalLease(acquired, () => Release(index), () => MarkFailed(index));
        }
        catch (UnauthorizedAccessException exception)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.InvalidInput, "protect_authorization_failed", exception.Message);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or NotSupportedException && exception is not ObjectDisposedException)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.InvalidInput, "protect_stream_configuration", exception.Message);
        }
        catch (Exception exception) when (exception is HttpRequestException or MediaProcessException or TimeoutException)
        {
            if (exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
            {
                throw Failure(request.ChannelId, PhysicalStreamFailureCategory.Unavailable, "protect_rate_limited", exception.Message);
            }
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.Unavailable, "source_unavailable", exception.Message);
        }
        finally
        {
            if (!receiver.Streaming)
            {
                try
                {
                    if (acquired is not null)
                    {
                        await acquired.DisposeAsync();
                    }
                }
                finally
                {
                    Release(index);
                }
            }
        }
    }

    /// <summary>Configures the shared network acquisition for a validated Protect RTSPS input.</summary>
    internal static NetworkStreamRequest CreateAcquisitionRequest(Uri source, string? certificateAuthorityFile = null, bool skipCertificateValidation = false) => new()
    {
        Source = source,
        VerifyTlsCertificates = !skipCertificateValidation,
        CertificateAuthorityFile = certificateAuthorityFile,
        RequireExplicitTlsVerification = true,
        PinRtspTlsHost = true,
        AllowedRtspMediaTypes = "video+audio",
        RequireH264OrHevcVideo = true,
        RepeatVideoHeaders = true,
        ResourceRole = "camera-acquisition",
        StartupTimeout = TimeSpan.FromSeconds(35),
        UnusableMediaMessage = "The secure camera stream did not deliver usable random-access MPEG-TS video. Check its codec and stream configuration.",
        StartupTimeoutMessage = "The secure camera stream did not deliver usable video within the startup deadline.",
        DescribeFailure = failure => failure switch
        {
            NetworkStreamFailure.Rejected => "The camera rejected the stream URL; refresh the camera stream settings.",
            NetworkStreamFailure.Tls => "The camera TLS connection failed; check its certificate and hostname. Schannel requires operating-system trust; other TLS backends can use a CA file.",
            NetworkStreamFailure.UnsupportedFormat => "The camera codec or secure transport is not supported by this MPEG-TS acquisition.",
            _ => "The camera media connection ended; check camera availability, stream quality, and RTSPS compatibility."
        }
    };

    /// <inheritdoc />
    public async Task<PhysicalDeviceStatusSnapshot> RefreshStatusAsync(CancellationToken cancellationToken = default)
    {
        var cameras = (await client.GetCamerasAsync(cancellationToken)).ToDictionary(camera => camera.Id, StringComparer.Ordinal);
        IReadOnlyDictionary<string, ProtectConnection> connections = new Dictionary<string, ProtectConnection>();
        string? telemetryError = null;
        try
        {
            connections = await client.GetConnectionsAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
        {
            telemetryError = exception.Message;
        }
        lock (_gate)
        {
            return new PhysicalDeviceStatusSnapshot
            {
                Device = Snapshot,
                ObservedAtUtc = DateTimeOffset.UtcNow,
                ReceiversAreStreamSlots = true,
                Details = new Dictionary<string, string>
                {
                    ["protectVersion"] = version,
                    ["cameras"] = cameras.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["streamQuality"] = configuration.Quality,
                    ["signalTelemetry"] = telemetryError ?? (string.IsNullOrWhiteSpace(configuration.TelemetryUsername) ? "Private telemetry not configured; signal unavailable." : "Private API (optional)"),
                    ["liveViewHealth"] = string.Join("; ", _compositionHealth.Values)
                },
                Receivers = _receivers.Select(pair =>
                {
                    var active = pair.Value;
                    var connected = cameras.TryGetValue(active.Channel.ProviderKey, out var camera) && camera.State == "CONNECTED";
                    connections.TryGetValue(active.Channel.ProviderKey, out var connection);
                    return new PhysicalReceiverStatus
                    {
                        Index = pair.Key,
                        SourceChannelId = active.Channel,
                        Channel = camera?.Name,
                        ChannelName = camera?.Name,
                        IsActive = true,
                        IsStreaming = connected && active.Streaming,
                        HasLock = connected && active.Streaming,
                        SignalStrength = connected && active.Streaming ? connection?.Strength : null,
                        SignalError = !connected || !active.Streaming ? "Protect camera media is unavailable." :
                            telemetryError ?? connection?.Error ?? (connection is null ? "Protect connection telemetry is unavailable." : null)
                    };
                }).ToArray()
            };
        }
    }

    /// <inheritdoc />
    public Task<PhysicalDeviceStatusSnapshot> RefreshDeviceInformationAsync(CancellationToken cancellationToken = default) => RefreshStatusAsync(cancellationToken);

    /// <inheritdoc />
    public Uri CreateDiagnosticUri(string providerKey) => new($"unifi-protect://{id.Value:N}/{Uri.EscapeDataString(providerKey)}");

    private PhysicalStreamAcquisitionException Failure(SourceChannelId channel, PhysicalStreamFailureCategory category, string code, string message) =>
        new(category, code, message, category is PhysicalStreamFailureCategory.Unavailable or PhysicalStreamFailureCategory.NoSignal or PhysicalStreamFailureCategory.Capacity, id, channel);

    private void Release(int index)
    {
        lock (_gate)
        {
            _receivers.Remove(index);
        }
    }

    private void MarkFailed(int index)
    {
        lock (_gate)
        {
            if (_receivers.TryGetValue(index, out var receiver))
            {
                receiver.Streaming = false;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _shutdown.Cancel();
        client.Dispose();
    }

    private sealed class Receiver(SourceChannelId channel)
    {
        /// <summary>Gets the stable camera identity.</summary>
        public SourceChannelId Channel { get; } = channel;
        /// <summary>Gets or sets the observed acquisition state.</summary>
        public bool Streaming { get; set; }
    }

    private sealed class PhysicalLease(IMediaStreamLease mediaLease, Action release, Action failed) : Stream, IPhysicalStreamLease
    {
        private int _disposed;
        /// <inheritdoc />
        public Stream Stream => this;
        /// <inheritdoc />
        public string? ContentType => mediaLease.ContentType;
        /// <inheritdoc />
        public IReadOnlyList<string> ResourceIds => mediaLease.ResourceIds;
        /// <inheritdoc />
        public VideoEncodingSnapshot? VideoEncoding => mediaLease.VideoEncoding;
        /// <inheritdoc />
        public StreamProcessingSnapshot? Processing => mediaLease.Processing;
        /// <inheritdoc />
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            try
            {
                return await mediaLease.Stream.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or MediaProcessException)
            {
                failed();
                throw new IOException("The Protect camera media connection failed.", exception);
            }
        }
        /// <inheritdoc />
        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            try
            {
                await mediaLease.DisposeAsync();
            }
            finally
            {
                release();
                GC.SuppressFinalize(this);
            }
        }
        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }
        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        /// <inheritdoc />
        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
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
