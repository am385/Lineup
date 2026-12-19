using System.Net;
using System.Net.Http.Headers;

namespace Lineup.Plugin.M3U;

/// <summary>Owns bounded HTTP access to one configured playlist and its HTTP(S) streams.</summary>
internal sealed class M3uHttpClient : IDisposable
{
    private static readonly TimeSpan _playlistTimeout = TimeSpan.FromSeconds(30);
    private readonly HttpClient _client;
    private readonly M3uPhysicalConfiguration _configuration;

    /// <summary>Initializes a client with redirect, connection and TLS policy from the configuration.</summary>
    /// <param name="configuration">The validated source configuration.</param>
    /// <param name="handler">Optional replacement handler; the client takes ownership.</param>
    public M3uHttpClient(M3uPhysicalConfiguration configuration, HttpMessageHandler? handler = null)
    {
        _configuration = configuration;
        _client = new HttpClient(handler ?? CreateHandler(configuration.SkipCertificateValidation), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        PlaylistUrl = new Uri(configuration.PlaylistUrl, UriKind.Absolute);
    }

    /// <summary>Gets the configured playlist location.</summary>
    public Uri PlaylistUrl { get; }

    /// <summary>Downloads and parses the playlist within the playlist deadline.</summary>
    /// <param name="cancellationToken">Token used to cancel the request.</param>
    /// <returns>The parsed playlist.</returns>
    /// <exception cref="HttpRequestException">The provider returned an unsuccessful response.</exception>
    /// <exception cref="InvalidDataException">The response exceeds a limit or is not an extended M3U playlist.</exception>
    /// <exception cref="TimeoutException">The playlist was not received within the deadline.</exception>
    public async Task<M3uPlaylist> GetPlaylistAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_playlistTimeout);
        try
        {
            using var request = CreateRequest(PlaylistUrl, null);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > M3uPlaylistParser.MaximumBytes)
            {
                throw new InvalidDataException($"The playlist exceeds the {M3uPlaylistParser.MaximumBytes / (1024 * 1024)} MiB limit.");
            }
            await using var content = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await M3uPlaylistParser.ParseAsync(content, response.RequestMessage?.RequestUri ?? PlaylistUrl, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The M3U playlist was not received within 30 seconds.");
        }
    }

    /// <summary>Sends a streaming GET for one HTTP(S) entry, returning after response headers arrive.</summary>
    /// <param name="entry">The playlist entry whose player options apply.</param>
    /// <param name="cancellationToken">Token used to cancel the request.</param>
    /// <returns>The response; the caller owns its disposal.</returns>
    public async Task<HttpResponseMessage> OpenStreamAsync(M3uEntry entry, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(entry.StreamUrl, entry);
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>Gets the user agent for one entry, preferring the entry's player option.</summary>
    public string? GetUserAgent(M3uEntry? entry) =>
        entry?.Options.TryGetValue("http-user-agent", out var agent) == true && !string.IsNullOrWhiteSpace(agent) ? agent : _configuration.UserAgent;

    /// <summary>Gets request headers from one entry's player options.</summary>
    public static IReadOnlyDictionary<string, string> GetHeaders(M3uEntry entry)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in entry.Options)
        {
            if (string.Equals(key, "http-referrer", StringComparison.OrdinalIgnoreCase))
            {
                headers["Referer"] = value;
            }
            else if (key.StartsWith("http-header:", StringComparison.OrdinalIgnoreCase) && key.Length > "http-header:".Length)
            {
                headers[key["http-header:".Length..]] = value;
            }
        }
        return headers;
    }

    private HttpRequestMessage CreateRequest(Uri uri, M3uEntry? entry)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (GetUserAgent(entry) is { } agent && !string.IsNullOrWhiteSpace(agent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", agent.Trim());
        }
        if (entry is not null)
        {
            foreach (var (name, value) in GetHeaders(entry))
            {
                if (value.AsSpan().IndexOfAny('\r', '\n') < 0)
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return request;
    }

    /// <summary>Creates a handler with bounded redirects, transparent decompression and optional insecure certificate acceptance.</summary>
    /// <param name="skipCertificateValidation">Whether to accept any server certificate.</param>
    /// <returns>A new handler owned by the caller.</returns>
    internal static SocketsHttpHandler CreateHandler(bool skipCertificateValidation)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false
        };
        if (skipCertificateValidation)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }
        return handler;
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();
}
