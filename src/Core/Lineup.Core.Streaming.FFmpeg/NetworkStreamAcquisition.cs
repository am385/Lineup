namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Describes one provider-neutral network media source to acquire as MPEG-TS.</summary>
public sealed record NetworkStreamRequest
{
    /// <summary>Gets the absolute HTTP(S), RTSP(S), UDP or RTP source URL.</summary>
    public required Uri Source { get; init; }

    /// <summary>Gets an optional HTTP user agent.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Gets optional HTTP request headers sent with HTTP(S) sources.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets whether TLS certificates and host names are verified for HTTPS and RTSPS sources.
    /// For HLS sources only the first playlist connection is verified, because FFmpeg does not apply this to variant playlists or segments.
    /// </summary>
    public bool VerifyTlsCertificates { get; init; } = true;
}

/// <summary>Acquires a provider-neutral network source as an owned MPEG-TS stream using codec copy.</summary>
/// <remarks>HTTP(S) sources include progressive MPEG-TS and HLS playlists; nested protocols are restricted to the source's protocol family.</remarks>
public sealed class NetworkStreamAcquisition(IMediaProcessFactory processFactory, TimeProvider? timeProvider = null)
{
    /// <summary>Gets the bounded startup deadline for the first usable random-access media.</summary>
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    private const string UnusableMediaMessage = "The network source did not deliver usable random-access MPEG-TS media. Check its codec and stream format.";

    // FFmpeg counts the UDP fifo_size in 188-byte packets, so 50,000 packets is about 9.4 MB per stream.
    private const string UdpFifoPackets = "50000";
    private static readonly IReadOnlyDictionary<string, string> _protocolWhitelists = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["http"] = "http,https,tls,tcp,crypto",
        ["https"] = "http,https,tls,tcp,crypto",
        ["rtsp"] = "rtsp,rtsps,rtp,udp,tcp,tls",
        ["rtsps"] = "rtsp,rtsps,rtp,udp,tcp,tls",
        ["udp"] = "udp",
        ["rtp"] = "rtp,udp"
    };

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Gets the lowercase URL schemes this acquisition accepts.</summary>
    public static IReadOnlyCollection<string> SupportedSchemes => [.. _protocolWhitelists.Keys];

    /// <summary>Gets whether a URL is an absolute source with a supported scheme and no fragment.</summary>
    public static bool IsSupported(Uri source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.IsAbsoluteUri && _protocolWhitelists.ContainsKey(source.Scheme) && source.Fragment.Length == 0 && source.Host.Length != 0;
    }

    /// <summary>Opens a source within a bounded startup deadline without tying established media lifetime to the startup token.</summary>
    public async ValueTask<IMediaStreamLease> OpenAsync(NetworkStreamRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = CreateArguments(request);
        using var timeout = new CancellationTokenSource(StartupTimeout, _clock);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        MpegTsProcessLease? lease = null;
        try
        {
            var process = processFactory.Start(new MediaProcessRequest
            {
                FileName = "ffmpeg",
                Arguments = arguments,
                RedirectStandardOutput = true
            });
            OwnedMediaProcess.SetResourceRole(process, "network-acquisition");
            lease = new MpegTsProcessLease(process, null, UnusableMediaMessage, DescribeTerminal);
            await lease.VerifyAsync(startup.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return lease;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
            throw new TimeoutException("The network source did not deliver usable media within the startup deadline.");
        }
        catch
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
            throw;
        }
    }

    /// <summary>Builds a protocol-restricted input and codec-copy MPEG-TS output with the first video and all audio streams.</summary>
    private static IReadOnlyList<string> CreateArguments(NetworkStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = request.Source;
        if (!IsSupported(source))
        {
            throw new ArgumentException($"An absolute {string.Join(", ", SupportedSchemes)} URL with a host and without a fragment is required.", nameof(request));
        }
        var scheme = source.Scheme;
        List<string> arguments = ["-hide_banner", "-nostdin", "-loglevel", "warning", "-protocol_whitelist", _protocolWhitelists[scheme]];
        switch (scheme)
        {
            case "http" or "https":
                arguments.AddRange([
                    "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "5",
                    "-rw_timeout", "15000000"
                ]);
                AddHttpIdentity(arguments, request);
                break;
            case "rtsp" or "rtsps":
                arguments.AddRange(["-rtsp_transport", "tcp", "-timeout", "15000000"]);
                break;
            case "udp":
                arguments.AddRange(["-timeout", "15000000", "-overrun_nonfatal", "1", "-fifo_size", UdpFifoPackets]);
                break;
        }
        // The TLS layer verifies each connection against its own host, so -verifyhost is omitted to keep redirects and CDN hosts working.
        // FFmpeg's HLS demuxer does not pass -tls_verify on to variant playlists or segments; only the first connection is verified.
        if (request.VerifyTlsCertificates && scheme is "https" or "rtsps")
        {
            arguments.AddRange(["-tls_verify", "1"]);
        }
        arguments.AddRange([
            "-i", source.AbsoluteUri, "-map", "0:v:0?", "-map", "0:a?", "-c", "copy",
            "-mpegts_flags", "+resend_headers", "-f", "mpegts", "pipe:1"
        ]);
        return arguments;
    }

    private static void AddHttpIdentity(List<string> arguments, NetworkStreamRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.UserAgent))
        {
            RejectLineBreaks(request.UserAgent, "user agent");
            arguments.AddRange(["-user_agent", request.UserAgent.Trim()]);
        }
        if (request.Headers.Count == 0)
        {
            return;
        }
        var headers = new System.Text.StringBuilder();
        foreach (var (name, value) in request.Headers.OrderBy(header => header.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(character => character <= ' ' || character == ':' || character > '~'))
            {
                throw new ArgumentException("HTTP header names must be non-empty visible ASCII tokens.", nameof(request));
            }
            RejectLineBreaks(value, "header value");
            headers.Append(name).Append(": ").Append(value.Trim()).Append("\r\n");
        }
        arguments.AddRange(["-headers", headers.ToString()]);
    }

    private static void RejectLineBreaks(string value, string description)
    {
        if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException($"The HTTP {description} cannot contain line breaks.", nameof(value));
        }
    }

    /// <summary>Maps retained FFmpeg stderr to a safe terminal reason that never repeats source URLs or credentials.</summary>
    private static string DescribeTerminal(string errors)
    {
        if (MediaProcessDiagnostics.ContainsAny(errors, "401", "403"))
        {
            return "The network source rejected the request; check the stream URL and any required credentials.";
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "404"))
        {
            return "The network source reported that the stream was not found.";
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "certificate", "tls", "ssl"))
        {
            return "The network source TLS connection failed; check its certificate and host name.";
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "refused", "timed out", "unreachable", "resolve", "not known"))
        {
            return "The network source could not be reached.";
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "codec", "not supported", "invalid data"))
        {
            return "The network source format or codec cannot be copied into MPEG-TS.";
        }
        return "The network source connection ended; check source availability and stream format.";
    }
}
