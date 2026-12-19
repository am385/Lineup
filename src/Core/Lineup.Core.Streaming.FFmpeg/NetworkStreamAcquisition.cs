using System.Buffers.Binary;
using System.Text.RegularExpressions;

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

    /// <summary>Gets an optional PEM CA file for verified TLS connections.</summary>
    public string? CertificateAuthorityFile { get; init; }

    /// <summary>Gets whether to probe TLS verification support and explicitly pass the selected TLS verification value.</summary>
    public bool RequireExplicitTlsVerification { get; init; }

    /// <summary>Gets whether to pin hostname verification to the URL's host for a direct RTSPS source.</summary>
    public bool PinRtspTlsHost { get; init; }

    /// <summary>Gets optional RTSP demuxer media flags, for example <c>video+audio</c>.</summary>
    public string? AllowedRtspMediaTypes { get; init; }

    /// <summary>Gets whether the source must contain video.</summary>
    public bool RequireVideo { get; init; }

    /// <summary>Gets whether to require H.264 or HEVC video at startup. Implies required video.</summary>
    public bool RequireH264OrHevcVideo { get; init; }

    /// <summary>Gets whether to repeat video codec headers on output packets.</summary>
    public bool RepeatVideoHeaders { get; init; }

    /// <summary>Gets the resource role assigned to the acquisition process.</summary>
    public string ResourceRole { get; init; } = "network-acquisition";

    /// <summary>Gets the deadline covering capability checks and the first usable media.</summary>
    public TimeSpan StartupTimeout { get; init; } = NetworkStreamAcquisition.StartupTimeout;

    /// <summary>Gets an optional safe error message for unusable startup media.</summary>
    public string? UnusableMediaMessage { get; init; }

    /// <summary>Gets an optional safe error message for a startup deadline failure.</summary>
    public string? StartupTimeoutMessage { get; init; }

    /// <summary>Gets an optional mapping from a classified failure to a safe terminal error message.</summary>
    public Func<NetworkStreamFailure, string>? DescribeFailure { get; init; }
}

/// <summary>Classifies a terminal network acquisition failure without exposing raw process diagnostics.</summary>
public enum NetworkStreamFailure
{
    /// <summary>The source rejected the request.</summary>
    Rejected,
    /// <summary>The source reported a missing resource.</summary>
    NotFound,
    /// <summary>TLS negotiation or verification failed.</summary>
    Tls,
    /// <summary>The network source could not be reached.</summary>
    Unreachable,
    /// <summary>The format or codec is unsupported.</summary>
    UnsupportedFormat,
    /// <summary>The connection ended without a classified failure.</summary>
    Ended
}

/// <summary>Acquires a provider-neutral network source as an owned MPEG-TS stream using codec copy.</summary>
/// <remarks>HTTP(S) sources include progressive MPEG-TS and HLS playlists; nested protocols are restricted to the source's protocol family.</remarks>
public sealed partial class NetworkStreamAcquisition(IMediaProcessFactory processFactory, TimeProvider? timeProvider = null)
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
    private readonly SemaphoreSlim _capabilitiesGate = new(1, 1);
    private readonly Dictionary<string, TlsCapabilities> _tlsCapabilities = new(StringComparer.Ordinal);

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
        ArgumentNullException.ThrowIfNull(request);
        var source = request.Source;
        if (!IsSupported(source))
        {
            throw new ArgumentException($"An absolute {string.Join(", ", SupportedSchemes)} URL with a host and without a fragment is required.", nameof(request));
        }
        if (request.PinRtspTlsHost && source.Scheme != "rtsps")
        {
            throw new ArgumentException("Explicit host pinning requires a direct RTSPS source.", nameof(request));
        }

        var isTls = source.Scheme is "https" or "rtsps";
        var pinHost = request.VerifyTlsCertificates && request.PinRtspTlsHost;
        var caFile = isTls && request.VerifyTlsCertificates && !string.IsNullOrWhiteSpace(request.CertificateAuthorityFile) ? request.CertificateAuthorityFile : null;
        var arguments = CreateArguments(request, isTls, pinHost, caFile);
        using var timeout = new CancellationTokenSource(request.StartupTimeout, _clock);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        MpegTsProcessLease? lease = null;
        try
        {
            if (isTls && (request.RequireExplicitTlsVerification || pinHost || caFile is not null))
            {
                var helpTopic = source.Scheme == "rtsps" ? "demuxer=rtsp" : "protocol=tls";
                await EnsureTlsSupportAsync(helpTopic, pinHost, caFile is not null, startup.Token);
            }
            startup.Token.ThrowIfCancellationRequested();
            var process = processFactory.Start(new MediaProcessRequest
            {
                FileName = "ffmpeg",
                Arguments = arguments,
                RedirectStandardOutput = true
            });
            OwnedMediaProcess.SetResourceRole(process, request.ResourceRole);
            var describeFailure = request.DescribeFailure ?? DescribeFailure;
            lease = new MpegTsProcessLease(process, request.RequireH264OrHevcVideo ? HasSupportedVideo : null,
                request.UnusableMediaMessage ?? UnusableMediaMessage, errors => describeFailure(ClassifyFailure(errors)));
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
            throw new TimeoutException(request.StartupTimeoutMessage ?? "The network source did not deliver usable media within the startup deadline.");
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

    private async Task EnsureTlsSupportAsync(string helpTopic, bool pinHost, bool usesCustomCa, CancellationToken cancellationToken)
    {
        await _capabilitiesGate.WaitAsync(cancellationToken);
        try
        {
            if (_tlsCapabilities.TryGetValue(helpTopic, out var cached) && GetTlsSupportError(cached, pinHost, usesCustomCa) is null)
            {
                return;
            }
            _tlsCapabilities.Remove(helpTopic);

            using var process = processFactory.Start(new MediaProcessRequest
            {
                FileName = "ffmpeg",
                Arguments = ["-h", helpTopic],
                RedirectStandardOutput = true
            });
            var output = MediaProcessDiagnostics.ReadTailAsync(process.StandardOutput);
            var errors = MediaProcessDiagnostics.ReadTailAsync(process.StandardError);
            TlsCapabilities capabilities;
            try
            {
                await process.WaitForExitAsync(cancellationToken);
                var options = await output.WaitAsync(cancellationToken);
                var build = await errors.WaitAsync(cancellationToken);
                if (process.ExitCode != 0)
                {
                    throw new NotSupportedException("FFmpeg could not report its TLS options. Install the pinned Jellyfin FFmpeg build.");
                }
                capabilities = new TlsCapabilities(
                    options.Contains("-tls_verify ", StringComparison.Ordinal),
                    options.Contains("-verifyhost ", StringComparison.Ordinal),
                    options.Contains("-ca_file ", StringComparison.Ordinal),
                    build.Contains("--enable-schannel", StringComparison.Ordinal));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync(CancellationToken.None);
                await MediaProcessAdmission.WaitForReleaseAsync(process);
                await Task.WhenAll(output, errors);
            }
            if (GetTlsSupportError(capabilities, pinHost, usesCustomCa) is { } error)
            {
                throw new NotSupportedException(error);
            }
            _tlsCapabilities.Add(helpTopic, capabilities);
        }
        finally
        {
            _capabilitiesGate.Release();
        }
    }

    private static string? GetTlsSupportError(TlsCapabilities capabilities, bool pinHost, bool usesCustomCa)
    {
        if (!capabilities.Verify || pinHost && !capabilities.VerifyHost || usesCustomCa && !capabilities.CaFile)
        {
            return "The FFmpeg build lacks the requested TLS options. Install the pinned Jellyfin FFmpeg build.";
        }
        return usesCustomCa && capabilities.UsesSchannel
            ? "This FFmpeg build uses Windows Schannel, which ignores PEM CA files. Trust the issuing CA in the operating-system store and leave the CA file setting empty."
            : null;
    }

    private static IReadOnlyList<string> CreateArguments(NetworkStreamRequest request, bool isTls, bool pinHost, string? caFile)
    {
        var source = request.Source;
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
                arguments.AddRange(["-rtsp_transport", "tcp"]);
                if (!string.IsNullOrWhiteSpace(request.AllowedRtspMediaTypes))
                {
                    arguments.AddRange(["-allowed_media_types", request.AllowedRtspMediaTypes]);
                }
                arguments.AddRange(["-timeout", "15000000"]);
                break;
            case "udp":
                arguments.AddRange(["-timeout", "15000000", "-overrun_nonfatal", "1", "-fifo_size", UdpFifoPackets]);
                break;
        }
        if (isTls && (request.VerifyTlsCertificates || request.RequireExplicitTlsVerification))
        {
            arguments.AddRange(["-tls_verify", request.VerifyTlsCertificates ? "1" : "0"]);
        }
        if (pinHost)
        {
            arguments.AddRange(["-verifyhost", source.DnsSafeHost]);
        }
        if (caFile is not null)
        {
            arguments.AddRange(["-ca_file", caFile]);
        }
        arguments.AddRange(["-i", source.AbsoluteUri, "-map", request.RequireVideo || request.RequireH264OrHevcVideo ? "0:v:0" : "0:v:0?", "-map", "0:a?", "-c", "copy"]);
        if (request.RepeatVideoHeaders)
        {
            arguments.AddRange(["-bsf:v:0", "dump_extra=freq=all"]);
        }
        arguments.AddRange(["-mpegts_flags", "+resend_headers", "-f", "mpegts", "pipe:1"]);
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
    private static NetworkStreamFailure ClassifyFailure(string errors)
    {
        var notFound = false;
        foreach (Match match in TerminalStatusPattern().Matches(errors))
        {
            if (!match.Groups[1].ValueSpan.SequenceEqual("404"))
            {
                return NetworkStreamFailure.Rejected;
            }
            notFound = true;
        }
        if (notFound)
        {
            return NetworkStreamFailure.NotFound;
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "certificate", "tls", "ssl"))
        {
            return NetworkStreamFailure.Tls;
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "refused", "timed out", "unreachable", "resolve", "not known"))
        {
            return NetworkStreamFailure.Unreachable;
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "codec", "not supported", "invalid data"))
        {
            return NetworkStreamFailure.UnsupportedFormat;
        }
        return NetworkStreamFailure.Ended;
    }

    [GeneratedRegex(
        @"^[ \t]*(?:\[[^\]\r\n]+\][ \t]+)?(?:HTTP error |(?:Error opening input(?: files)?: )?Server returned |method [A-Z_]+ failed: )(40[134])(?=[ \t]|\r?$)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TerminalStatusPattern();

    private static string DescribeFailure(NetworkStreamFailure failure) => failure switch
    {
        NetworkStreamFailure.Rejected => "The network source rejected the request; check the stream URL and any required credentials.",
        NetworkStreamFailure.NotFound => "The network source reported that the stream was not found.",
        NetworkStreamFailure.Tls => "The network source TLS connection failed; check its certificate and host name.",
        NetworkStreamFailure.Unreachable => "The network source could not be reached.",
        NetworkStreamFailure.UnsupportedFormat => "The network source format or codec cannot be copied into MPEG-TS.",
        _ => "The network source connection ended; check source availability and stream format."
    };

    private static bool HasSupportedVideo(ReadOnlyMemory<byte> prefix)
    {
        var mapPid = -1;
        var program = 0;
        for (var offset = 0; offset + MpegTsPacket.Size <= prefix.Length; offset += MpegTsPacket.Size)
        {
            var packet = prefix.Span.Slice(offset, MpegTsPacket.Size);
            if (!MpegTsPacket.StartsUnit(packet))
            {
                continue;
            }
            var pid = MpegTsPacket.GetPid(packet);
            if (pid == 0)
            {
                MpegTsProgramTables.TryReadAssociation(MpegTsPacket.GetPayload(packet), out program, out mapPid);
            }
            else if (pid == mapPid)
            {
                var section = MpegTsProgramTables.ReadSection(MpegTsPacket.GetPayload(packet), 2);
                if (section.Length < 16 || BinaryPrimitives.ReadUInt16BigEndian(section[3..]) != program)
                {
                    continue;
                }
                var end = section.Length - 4;
                var entry = 12 + (BinaryPrimitives.ReadUInt16BigEndian(section[10..]) & 0xfff);
                while (entry + 5 <= end)
                {
                    var next = entry + 5 + (BinaryPrimitives.ReadUInt16BigEndian(section[(entry + 3)..]) & 0xfff);
                    if (next > end)
                    {
                        return false;
                    }
                    if ((BinaryPrimitives.ReadUInt16BigEndian(section[(entry + 1)..]) & 0x1fff) == 0x100)
                    {
                        return section[entry] is 0x1b or 0x24
                            ? true : throw new NotSupportedException("The network acquisition requires H.264 or HEVC video; this codec cannot be copied into the supported MPEG-TS pipeline.");
                    }
                    entry = next;
                }
            }
        }
        return false;
    }

    private sealed record TlsCapabilities(bool Verify, bool VerifyHost, bool CaFile, bool UsesSchannel);
}
