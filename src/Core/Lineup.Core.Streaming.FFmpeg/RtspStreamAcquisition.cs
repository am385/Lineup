using System.Diagnostics;
using System.Buffers.Binary;

namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Acquires an RTSPS source as an owned MPEG-TS stream, verifying certificates unless the caller explicitly opts out.</summary>
public sealed class RtspStreamAcquisition(IMediaProcessFactory processFactory, TimeProvider? timeProvider = null)
{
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
        NetworkLease? lease = null;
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
            lease = new NetworkLease(process);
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

    private sealed class NetworkLease : Stream, IMediaStreamLease
    {
        private readonly Process _process;
        private readonly Task<string> _errors;
        private Stream _output;
        private int _disposed;

        /// <summary>Starts draining stderr immediately without publishing credential-bearing FFmpeg diagnostics.</summary>
        public NetworkLease(Process process)
        {
            _process = process;
            _output = process.StandardOutput.BaseStream;
            _errors = MediaProcessDiagnostics.ReadTailAsync(process.StandardError);
        }

        /// <inheritdoc />
        public Stream Stream => this;
        /// <inheritdoc />
        public string ContentType => "video/mp2t";
        /// <inheritdoc />
        public IReadOnlyList<string> ResourceIds => OwnedMediaProcess.GetResourceIds(_process);

        /// <summary>Requires video PES and random-access signaling, retaining the validated prefix.</summary>
        public async Task VerifyAsync(CancellationToken cancellationToken)
        {
            try
            {
                _output = await MpegTsStartupStream.VerifyAsync(_output, 1, cancellationToken, HasSupportedVideo);
            }
            catch (InvalidDataException)
            {
                if (_process.HasExited)
                {
                    await ThrowTerminalAsync(cancellationToken);
                }
                throw new MediaProcessException("The secure camera stream did not deliver usable random-access MPEG-TS video. Check its codec and stream configuration.");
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
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
                await _process.WaitForExitAsync(CancellationToken.None);
                await MediaProcessAdmission.WaitForReleaseAsync(_process);
                await _errors;
            }
            finally
            {
                _process.Dispose();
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
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (buffer.IsEmpty)
            {
                return 0;
            }
            var read = await _output.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                await ThrowTerminalAsync(cancellationToken);
            }
            return read;
        }

        private async Task ThrowTerminalAsync(CancellationToken cancellationToken)
        {
            await _process.WaitForExitAsync(cancellationToken);
            var errors = await _errors.WaitAsync(cancellationToken);
            var reason = errors.Contains("401", StringComparison.Ordinal) || errors.Contains("403", StringComparison.Ordinal)
                ? "The camera rejected the stream URL; refresh the camera stream settings."
                : errors.Contains("certificate", StringComparison.OrdinalIgnoreCase) || errors.Contains("tls", StringComparison.OrdinalIgnoreCase)
                    ? "The camera TLS connection failed; check its certificate and hostname. Schannel requires operating-system trust; other TLS backends can use a CA file."
                    : errors.Contains("codec", StringComparison.OrdinalIgnoreCase) || errors.Contains("not supported", StringComparison.OrdinalIgnoreCase)
                        ? "The camera codec or secure transport is not supported by this MPEG-TS acquisition."
                        : "The camera media connection ended; check camera availability, stream quality, and RTSPS compatibility.";
            throw new MediaProcessException(_process.ExitCode, reason);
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
