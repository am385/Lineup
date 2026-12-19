using System.Globalization;
using System.Net;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Plugin.M3U;

/// <summary>One M3U playlist's channel lineup and finite, Core-shared network stream acquisitions.</summary>
internal sealed class M3uPhysicalTunerDevice : IPhysicalTunerDevice, IPhysicalDeviceStatusCapability, IPhysicalDeviceInformationCapability,
    IPhysicalStreamDiagnosticCapability, IDisposable
{
    private const int MpegTsPacketSize = 188;
    private static readonly TimeSpan _httpStartupTimeout = TimeSpan.FromSeconds(30);
    private readonly PhysicalDeviceId _id;
    private readonly M3uPhysicalConfiguration _configuration;
    private readonly M3uHttpClient _client;
    private readonly NetworkStreamAcquisition _media;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Dictionary<int, Receiver> _receivers = [];
    private readonly CancellationTokenSource _shutdown = new();
    private IReadOnlyDictionary<string, M3uMappedChannel> _channels = new Dictionary<string, M3uMappedChannel>(StringComparer.Ordinal);
    private M3uPlaylist? _playlist;
    private bool _disposed;

    /// <summary>Initializes a device without network access; the lineup is fetched on refresh.</summary>
    public M3uPhysicalTunerDevice(PhysicalDeviceId id, string name, M3uPhysicalConfiguration configuration, M3uHttpClient client, NetworkStreamAcquisition media)
    {
        _id = id;
        _configuration = configuration;
        _client = client;
        _media = media;
        Snapshot = new PhysicalDeviceSnapshot { Id = id, Name = name, Kind = M3uPhysicalTunerDriver.DriverKind, Capacity = new(configuration.MaximumStreams) };
    }

    /// <inheritdoc />
    public PhysicalDeviceSnapshot Snapshot { get; }

    /// <summary>Gets the guide URL advertised by the most recently refreshed playlist.</summary>
    public Uri? GuideUrl => Volatile.Read(ref _playlist)?.GuideUrl;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PhysicalSourceChannel>> RefreshLineupAsync(CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            var playlist = await _client.GetPlaylistAsync(cancellationToken);
            var mapped = M3uChannelMapper.Map(_id, playlist, _configuration);
            Volatile.Write(ref _channels, mapped.ToDictionary(channel => channel.Channel.Id.ProviderKey, StringComparer.Ordinal));
            Volatile.Write(ref _playlist, playlist);
            return mapped.Select(channel => channel.Channel).ToArray();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<IPhysicalStreamLease> OpenStreamAsync(PhysicalStreamRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var entry = await ResolveEntryAsync(request.ChannelId, cancellationToken);
        var index = Reserve(request.ChannelId);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        IPhysicalStreamLease? lease = null;
        try
        {
            lease = await AcquireAsync(entry, request.ChannelId, index, startup.Token);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _receivers[index].Streaming = true;
            }
            return lease;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.InvalidInput, "m3u_stream_configuration", exception.Message, exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or MediaProcessException or TimeoutException or IOException and not PhysicalStreamAcquisitionException)
        {
            throw Failure(request.ChannelId, PhysicalStreamFailureCategory.Unavailable, "source_unavailable", exception.Message, exception);
        }
        finally
        {
            if (!IsStreaming(index))
            {
                try
                {
                    if (lease is not null)
                    {
                        await lease.DisposeAsync();
                    }
                }
                finally
                {
                    Release(index);
                }
            }
        }
    }

    /// <inheritdoc />
    public Task<PhysicalDeviceStatusSnapshot> RefreshStatusAsync(CancellationToken cancellationToken = default)
    {
        var playlist = Volatile.Read(ref _playlist);
        var channels = Volatile.Read(ref _channels);
        lock (_gate)
        {
            return Task.FromResult(new PhysicalDeviceStatusSnapshot
            {
                Device = Snapshot,
                ObservedAtUtc = DateTimeOffset.UtcNow,
                ReceiversAreStreamSlots = true,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["playlistHost"] = _client.PlaylistUrl.Authority,
                    ["channels"] = channels.Count.ToString(CultureInfo.InvariantCulture),
                    ["skippedEntries"] = (playlist?.SkippedEntries ?? 0).ToString(CultureInfo.InvariantCulture)
                },
                Receivers = _receivers.Select(pair => new PhysicalReceiverStatus
                {
                    Index = pair.Key,
                    SourceChannelId = pair.Value.Channel,
                    Channel = channels.TryGetValue(pair.Value.Channel.ProviderKey, out var channel) ? channel.Channel.ProviderNumber : null,
                    ChannelName = channel?.Channel.ProviderName,
                    IsActive = true,
                    IsStreaming = pair.Value.Streaming,
                    HasLock = pair.Value.Streaming,
                    SignalError = pair.Value.Streaming ? null : "The M3U stream is starting or has failed."
                }).ToArray()
            });
        }
    }

    /// <inheritdoc />
    public Task<PhysicalDeviceStatusSnapshot> RefreshDeviceInformationAsync(CancellationToken cancellationToken = default) => RefreshStatusAsync(cancellationToken);

    /// <inheritdoc />
    public Uri CreateDiagnosticUri(string providerKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        return new Uri($"m3u://{_id.Value:N}/{Uri.EscapeDataString(providerKey)}");
    }

    /// <summary>Gets the playlist's advertised guide URL and every <c>tvg-id</c>, downloading the playlist first when it has not been loaded.</summary>
    /// <param name="cancellationToken">Token used to cancel a required playlist download.</param>
    /// <returns>The guide context for guide sources subscribed to this device.</returns>
    internal async Task<M3uGuideContext> GetGuideContextAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _playlist) is null)
        {
            await RefreshLineupAsync(cancellationToken);
        }
        var playlist = Volatile.Read(ref _playlist)!;
        var tvgIds = playlist.Entries.Select(entry => entry.TvgId?.Trim()).OfType<string>().Where(id => id.Length != 0).ToHashSet(StringComparer.Ordinal);
        return new M3uGuideContext(playlist.GuideUrl, tvgIds);
    }

    private async Task<M3uEntry> ResolveEntryAsync(SourceChannelId channelId, CancellationToken cancellationToken)
    {
        if (channelId.PhysicalDeviceId != _id)
        {
            throw Failure(channelId, PhysicalStreamFailureCategory.NotFound, "source_not_found", "The requested channel belongs to a different physical device.");
        }
        if (Volatile.Read(ref _playlist) is null)
        {
            try
            {
                await RefreshLineupAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or TimeoutException)
            {
                throw Failure(channelId, PhysicalStreamFailureCategory.Unavailable, "source_unavailable", "The M3U playlist could not be refreshed.", exception);
            }
        }
        return Volatile.Read(ref _channels).TryGetValue(channelId.ProviderKey, out var channel)
            ? channel.Entry
            : throw Failure(channelId, PhysicalStreamFailureCategory.NotFound, "source_not_found", "The requested channel is not in this M3U playlist.");
    }

    private async Task<IPhysicalStreamLease> AcquireAsync(M3uEntry entry, SourceChannelId channelId, int index, CancellationToken cancellationToken)
    {
        if (entry.StreamUrl.Scheme is "http" or "https" && !IsPlaylistUrl(entry.StreamUrl))
        {
            var direct = await TryOpenDirectAsync(entry, channelId, index, cancellationToken);
            if (direct is not null)
            {
                return direct;
            }
        }
        var media = await _media.OpenAsync(new NetworkStreamRequest
        {
            Source = entry.StreamUrl,
            UserAgent = _client.GetUserAgent(entry),
            Headers = entry.StreamUrl.Scheme is "http" or "https" ? M3uHttpClient.GetHeaders(entry) : new Dictionary<string, string>(),
            VerifyTlsCertificates = !_configuration.SkipCertificateValidation
        }, cancellationToken);
        return new M3uStreamLease(media.Stream, default, media.ContentType, media.ResourceIds, media, () => Release(index), () => MarkFailed(index));
    }

    /// <summary>Opens progressive HTTP MPEG-TS directly, preserving every elementary stream; returns null when FFmpeg must demux the source.</summary>
    private async Task<IPhysicalStreamLease?> TryOpenDirectAsync(M3uEntry entry, SourceChannelId channelId, int index, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_httpStartupTimeout);
        HttpResponseMessage? response = null;
        try
        {
            response = await _client.OpenStreamAsync(entry, deadline.Token);
            ThrowForStatus(response.StatusCode, channelId);
            if (response.Content.Headers.ContentType?.MediaType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true)
            {
                return null;
            }
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var prefix = new byte[MpegTsPacketSize * 2];
            var read = 0;
            int count;
            while (read < prefix.Length && (count = await stream.ReadAsync(prefix.AsMemory(read), deadline.Token)) > 0)
            {
                read += count;
            }
            if (read == 0 || prefix[0] != 0x47 || (read == prefix.Length && prefix[MpegTsPacketSize] != 0x47))
            {
                return null;
            }
            var lease = new M3uStreamLease(stream, prefix.AsMemory(0, read), "video/mp2t", [], response, () => Release(index), () => MarkFailed(index));
            response = null;
            return lease;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The M3U stream did not respond within 30 seconds.");
        }
        finally
        {
            response?.Dispose();
        }
    }

    private void ThrowForStatus(HttpStatusCode status, SourceChannelId channelId)
    {
        var code = (int)status;
        if (code is >= 200 and < 300)
        {
            return;
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw Failure(channelId, PhysicalStreamFailureCategory.InvalidInput, "m3u_stream_rejected",
                $"The M3U stream request was rejected with HTTP {code}; check the playlist credentials.");
        }
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            throw Failure(channelId, PhysicalStreamFailureCategory.NotFound, "source_not_found",
                $"The M3U stream was not found (HTTP {code}); refresh the playlist.");
        }
        throw Failure(channelId, PhysicalStreamFailureCategory.Unavailable, "source_unavailable", $"The M3U stream request failed with HTTP {code}.");
    }

    private static bool IsPlaylistUrl(Uri uri) =>
        uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);

    private int Reserve(SourceChannelId channelId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_receivers.Count >= _configuration.MaximumStreams)
            {
                throw Failure(channelId, PhysicalStreamFailureCategory.Capacity, "source_capacity_exceeded", "The configured M3U source stream limit has been reached.");
            }
            var index = 0;
            while (_receivers.ContainsKey(index))
            {
                index++;
            }
            _receivers.Add(index, new Receiver(channelId));
            return index;
        }
    }

    private bool IsStreaming(int index)
    {
        lock (_gate)
        {
            return _receivers.TryGetValue(index, out var receiver) && receiver.Streaming;
        }
    }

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

    private PhysicalStreamAcquisitionException Failure(SourceChannelId channel, PhysicalStreamFailureCategory category, string code, string message, Exception? inner = null) =>
        new(category, code, message, category is PhysicalStreamFailureCategory.Unavailable or PhysicalStreamFailureCategory.Capacity, _id, channel, inner);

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
        _client.Dispose();
    }

    private sealed class Receiver(SourceChannelId channel)
    {
        /// <summary>Gets the acquired channel identity.</summary>
        public SourceChannelId Channel { get; } = channel;

        /// <summary>Gets or sets whether media is currently flowing.</summary>
        public bool Streaming { get; set; }
    }
}
