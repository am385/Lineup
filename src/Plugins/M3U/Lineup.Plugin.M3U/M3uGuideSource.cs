using System.IO.Compression;
using System.Net.Http.Headers;
using Lineup.Core.Common.Guides;
using Lineup.Core.Extensibility.Guides;

namespace Lineup.Plugin.M3U;

/// <summary>Imports XMLTV guide data for one or more M3U playlist inputs, keyed by XMLTV channel identifier so channels bind by <c>tvg-id</c>.</summary>
internal sealed class M3uGuideSource : IGuideSource
{
    private static readonly TimeSpan _downloadTimeout = TimeSpan.FromMinutes(10);
    private readonly M3uGuideConfiguration _configuration;
    private readonly IReadOnlyList<M3uPhysicalTunerDevice> _devices;
    private readonly Func<HttpMessageHandler> _handlers;

    /// <summary>Initializes a guide source for resolved M3U devices.</summary>
    /// <param name="id">The guide source identity.</param>
    /// <param name="configuration">The validated guide configuration.</param>
    /// <param name="devices">The subscribed M3U playlist inputs.</param>
    /// <param name="handlers">Creates one HTTP handler per refresh.</param>
    public M3uGuideSource(GuideSourceId id, M3uGuideConfiguration configuration, IReadOnlyList<M3uPhysicalTunerDevice> devices, Func<HttpMessageHandler> handlers)
    {
        Id = id;
        _configuration = configuration;
        _devices = devices;
        _handlers = handlers;
    }

    /// <inheritdoc />
    public GuideSourceId Id { get; }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">No guide URL is available, a guide is invalid, or no channels match the subscribed playlists.</exception>
    public async Task<GuideImport> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var contexts = new List<M3uGuideContext>(_devices.Count);
        foreach (var device in _devices)
        {
            contexts.Add(await device.GetGuideContextAsync(cancellationToken));
        }
        var urls = SelectGuideUrls(contexts);
        if (urls.Count == 0)
        {
            throw new InvalidDataException("No XMLTV guide URL is configured, and the subscribed playlists do not advertise one.");
        }
        var options = new XmltvGuideReadOptions { IncludeChannel = CreateChannelFilter(contexts) };
        var channels = new Dictionary<string, GuideChannel>(StringComparer.Ordinal);
        var programs = new List<GuideProgram>();
        var rootMetadata = new List<XmltvSupplementalMetadata>();
        using var client = new HttpClient(_handlers(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        foreach (var url in urls)
        {
            var import = await DownloadAsync(client, url, options, cancellationToken);
            var owned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var channel in import.Channels)
            {
                if (channels.TryAdd(channel.Id.ProviderKey, channel))
                {
                    owned.Add(channel.Id.ProviderKey);
                }
            }
            programs.AddRange(import.Programs.Where(program => owned.Contains(program.ChannelId.ProviderKey)));
            if (XmltvSupplementalMetadata.Parse(import.SupplementalXml) is { } metadata)
            {
                rootMetadata.Add(metadata);
            }
        }
        if (channels.Count == 0)
        {
            throw new InvalidDataException(_configuration.ImportAllChannels
                ? "The XMLTV guide does not contain any channels."
                : "The XMLTV guide does not contain any channels whose identifiers match the subscribed playlists' tvg-id values.");
        }
        return CreateImport(channels, programs, rootMetadata);
    }

    private List<Uri> SelectGuideUrls(IReadOnlyList<M3uGuideContext> contexts)
    {
        if (!string.IsNullOrWhiteSpace(_configuration.GuideUrl))
        {
            return [new Uri(_configuration.GuideUrl.Trim(), UriKind.Absolute)];
        }
        return contexts.Select(context => context.GuideUrl).OfType<Uri>().Distinct().ToList();
    }

    private Func<string, bool>? CreateChannelFilter(IReadOnlyList<M3uGuideContext> contexts)
    {
        if (_configuration.ImportAllChannels)
        {
            return null;
        }
        var tvgIds = contexts.SelectMany(context => context.TvgIds).ToHashSet(StringComparer.Ordinal);
        return tvgIds.Contains;
    }

    private GuideImport CreateImport(Dictionary<string, GuideChannel> channels, List<GuideProgram> programs, List<XmltvSupplementalMetadata> rootMetadata)
    {
        var now = DateTimeOffset.UtcNow;
        var coverageStart = now;
        var coverageEnd = now.AddHours(1);
        if (programs.Count != 0)
        {
            coverageStart = programs.Min(program => program.StartUtc);
            coverageEnd = programs.Max(program => program.EndUtc);
        }
        return new GuideImport
        {
            SourceId = Id,
            Channels = channels.Values.ToArray(),
            Programs = programs,
            CoverageStartUtc = coverageStart,
            CoverageEndUtc = coverageEnd,
            FetchedAtUtc = now,
            SupplementalXml = XmltvSupplementalMetadata.Create(
                rootMetadata.SelectMany(metadata => metadata.Attributes).DistinctBy(attribute => attribute.Name),
                rootMetadata.SelectMany(metadata => metadata.Elements))
        };
    }

    /// <summary>Downloads and reads one guide, transparently decompressing gzip bodies that are not marked with a content encoding.</summary>
    private async Task<GuideImport> DownloadAsync(HttpClient client, Uri url, XmltvGuideReadOptions options, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(_configuration.UserAgent))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", _configuration.UserAgent.Trim());
            }
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            var prefix = new byte[2];
            var read = await body.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, deadline.Token);
            await using var content = new PrefixedReadStream(prefix.AsMemory(0, read), body);
            if (read == 2 && prefix[0] == 0x1F && prefix[1] == 0x8B)
            {
                await using var decompressed = new GZipStream(content, CompressionMode.Decompress);
                return await XmltvGuideReader.ReadAsync(decompressed, Id, options, deadline.Token);
            }
            return await XmltvGuideReader.ReadAsync(content, Id, options, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The XMLTV guide was not received within 10 minutes.");
        }
    }

    /// <summary>Replays bytes already read from a stream before continuing with the stream.</summary>
    private sealed class PrefixedReadStream(ReadOnlyMemory<byte> prefix, Stream inner) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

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
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefix.IsEmpty)
            {
                return await inner.ReadAsync(buffer, cancellationToken);
            }
            var count = Math.Min(buffer.Length, _prefix.Length);
            _prefix[..count].CopyTo(buffer);
            _prefix = _prefix[count..];
            return count;
        }

        /// <inheritdoc />
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        /// <inheritdoc />
        public override void Flush()
        {
        }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
