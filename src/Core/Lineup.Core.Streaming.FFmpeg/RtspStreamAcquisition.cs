using System.Buffers.Binary;

namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Acquires an RTSPS source as an owned MPEG-TS stream, verifying certificates unless the caller explicitly opts out.</summary>
public sealed class RtspStreamAcquisition(IMediaProcessFactory processFactory, TimeProvider? timeProvider = null)
{
    private const string UnusableVideoMessage = "The secure camera stream did not deliver usable random-access MPEG-TS video. Check its codec and stream configuration.";
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _capabilitiesGate = new(1, 1);
    private bool _tlsSupported;
    private bool _usesSchannel;

    /// <summary>Opens a source within a bounded startup deadline without tying established media lifetime to the startup token.</summary>
    public async ValueTask<IMediaStreamLease> OpenAsync(Uri source, string? certificateAuthorityFile, CancellationToken cancellationToken, bool skipCertificateValidation = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = CreateArguments(source, certificateAuthorityFile, skipCertificateValidation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35), _clock);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        MpegTsProcessLease? lease = null;
        try
        {
            await EnsureTlsSupportAsync(startup.Token);
            if (!skipCertificateValidation && _usesSchannel && !string.IsNullOrWhiteSpace(certificateAuthorityFile))
            {
                throw new NotSupportedException("This FFmpeg build uses Windows Schannel, which ignores PEM CA files. Trust the console CA in the operating-system store and leave the CA file setting empty.");
            }
            startup.Token.ThrowIfCancellationRequested();
            var process = processFactory.Start(new MediaProcessRequest
            {
                FileName = "ffmpeg",
                Arguments = arguments,
                RedirectStandardOutput = true
            });
            OwnedMediaProcess.SetResourceRole(process, "camera-acquisition");
            lease = new MpegTsProcessLease(process, HasSupportedVideo, UnusableVideoMessage, DescribeTerminal);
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
            throw new TimeoutException("The secure camera stream did not deliver usable video within the startup deadline.");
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

    private async Task EnsureTlsSupportAsync(CancellationToken cancellationToken)
    {
        await _capabilitiesGate.WaitAsync(cancellationToken);
        try
        {
            if (_tlsSupported)
            {
                return;
            }
            using var process = processFactory.Start(new MediaProcessRequest
            {
                FileName = "ffmpeg",
                Arguments = ["-h", "demuxer=rtsp"],
                RedirectStandardOutput = true
            });
            var output = MediaProcessDiagnostics.ReadTailAsync(process.StandardOutput);
            var errors = MediaProcessDiagnostics.ReadTailAsync(process.StandardError);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
                var options = await output.WaitAsync(cancellationToken);
                var build = await errors.WaitAsync(cancellationToken);
                if (process.ExitCode != 0 || !options.Contains("-tls_verify ", StringComparison.Ordinal) ||
                    !options.Contains("-verifyhost ", StringComparison.Ordinal) || !options.Contains("-ca_file ", StringComparison.Ordinal))
                {
                    throw new NotSupportedException("Secure camera acquisition requires RTSP tls_verify, verifyhost and ca_file support. Install the pinned Jellyfin FFmpeg build.");
                }
                _usesSchannel = build.Contains("--enable-schannel", StringComparison.Ordinal);
                _tlsSupported = true;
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
        }
        finally
        {
            _capabilitiesGate.Release();
        }
    }

    /// <summary>Builds an encrypted input, verifying certificates by default, and MPEG-TS output with required video and optional audio.</summary>
    internal static IReadOnlyList<string> CreateArguments(Uri source, string? certificateAuthorityFile, bool skipCertificateValidation = false)
    {
        if (!source.IsAbsoluteUri || source.Scheme != "rtsps" || source.UserInfo.Length != 0 || source.Fragment.Length != 0)
        {
            throw new ArgumentException("An RTSPS URL without userinfo or a fragment is required.", nameof(source));
        }
        List<string> arguments =
        [
            "-hide_banner", "-nostdin", "-loglevel", "warning",
            "-rtsp_transport", "tcp", "-allowed_media_types", "video+audio",
            "-timeout", "15000000", "-tls_verify", skipCertificateValidation ? "0" : "1"
        ];
        if (!skipCertificateValidation)
        {
            arguments.AddRange(["-verifyhost", source.DnsSafeHost]);
            if (!string.IsNullOrWhiteSpace(certificateAuthorityFile))
            {
                arguments.AddRange(["-ca_file", certificateAuthorityFile]);
            }
        }
        arguments.AddRange([
            "-i", source.AbsoluteUri, "-map", "0:v:0", "-map", "0:a?", "-c", "copy",
            "-bsf:v:0", "dump_extra=freq=all",
            "-mpegts_flags", "+resend_headers", "-f", "mpegts", "pipe:1"
        ]);
        return arguments;
    }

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
                            ? true : throw new NotSupportedException("The secure camera acquisition requires H.264 or HEVC video; this codec cannot be copied into the supported MPEG-TS pipeline.");
                    }
                    entry = next;
                }
            }
        }
        return false;
    }

    private static string DescribeTerminal(string errors)
    {
        if (MediaProcessDiagnostics.ContainsAny(errors, "401", "403"))
        {
            return "The camera rejected the stream URL; refresh the camera stream settings.";
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "certificate", "tls"))
        {
            return "The camera TLS connection failed; check its certificate and hostname. Schannel requires operating-system trust; other TLS backends can use a CA file.";
        }
        if (MediaProcessDiagnostics.ContainsAny(errors, "codec", "not supported"))
        {
            return "The camera codec or secure transport is not supported by this MPEG-TS acquisition.";
        }
        return "The camera media connection ended; check camera availability, stream quality, and RTSPS compatibility.";
    }
}
