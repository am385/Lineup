using System.Diagnostics;
using System.Globalization;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.TestSupport;
using Xunit;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Verifies owned RTSPS bridge readiness, prefix preservation, cancellation, safe errors and process cleanup without a console.</summary>
public sealed class ProtectNetworkAcquisitionTests
{
    /// <summary>Verifies required random-access video is retained and successful startup does not bind the media lifetime to its token.</summary>
    [Fact]
    public async Task Open_VideoOnly_PreservesPrefixAndEstablishedLifetime()
    {
        // Arrange
        var transport = VideoPacket();
        var factory = new CameraProcessFactory(transport, owned: true);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var acquisition = new NetworkStreamAcquisition(factory);
        var request = UniFiProtectDevice.CreateAcquisitionRequest(new Uri("rtsps://protect.test:7441/secret-token?enableSrtp"), "ca.pem");

        // Act
        await using (var lease = await acquisition.OpenAsync(request, startup.Token))
        {
            await startup.CancelAsync();
            var actual = new byte[transport.Length];
            await lease.Stream.ReadExactlyAsync(actual, TestContext.Current.CancellationToken);

            // Assert
            Assert.Equal(transport, actual);
            Assert.Equal("video/mp2t", lease.ContentType);
            Assert.Single(lease.ResourceIds);
            Assert.False(factory.Exited.IsCompleted);
            Assert.Equal([
                "-hide_banner", "-nostdin", "-loglevel", "warning", "-protocol_whitelist", "rtsp,rtsps,rtp,udp,tcp,tls",
                "-rtsp_transport", "tcp", "-allowed_media_types", "video+audio", "-timeout", "15000000",
                "-tls_verify", "1", "-verifyhost", "protect.test", "-ca_file", "ca.pem", "-i", request.Source.AbsoluteUri,
                "-map", "0:v:0", "-map", "0:a?", "-c", "copy", "-bsf:v:0", "dump_extra=freq=all", "-mpegts_flags", "+resend_headers", "-f", "mpegts", "pipe:1"
            ], factory.Request!.Arguments);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies malformed/missing video cannot publish a healthy stream and the failed process is reaped.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_NoUsableVideo_FailsAndReaps(bool randomAccessMissing)
    {
        // Arrange
        var transport = VideoPacket();
        transport[188 * 2 + 5] = randomAccessMissing ? (byte)0 : (byte)0x40;
        if (!randomAccessMissing)
        {
            transport[188 * 2 + 2] = 1; // Audio PID cannot stand in for the required video.
        }
        var factory = new CameraProcessFactory(transport, hold: false);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await new NetworkStreamAcquisition(factory).OpenAsync(UniFiProtectDevice.CreateAcquisitionRequest(new Uri("rtsps://protect.test/secret-token")), TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<MediaProcessException>(exception);
        Assert.DoesNotContain("secret-token", exception.ToString(), StringComparison.Ordinal);
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies a blocked startup is canceled only after the factory has transferred the owned process.</summary>
    [Fact]
    public async Task Open_CanceledStartup_ReapsBlockedProcess()
    {
        // Arrange
        var factory = new CameraProcessFactory([]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var request = UniFiProtectDevice.CreateAcquisitionRequest(new Uri("rtsps://protect.test/secret-token"));
        var pending = new NetworkStreamAcquisition(factory).OpenAsync(request, cancellation.Token).AsTask();

        // Act
        try
        {
            await factory.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
        var exception = await Record.ExceptionAsync(() => pending);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies the actual 35-second startup deadline, with deterministic clock ordering and process cleanup.</summary>
    [Fact]
    public async Task Open_StalledStartup_UsesBoundedDeadline()
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var factory = new CameraProcessFactory([]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var request = UniFiProtectDevice.CreateAcquisitionRequest(new Uri("rtsps://protect.test/token"));
        var pending = new NetworkStreamAcquisition(factory, clock).OpenAsync(request, cancellation.Token).AsTask();
        var outcome = Record.ExceptionAsync(async () => { await using var lease = await pending; }).AsTask();
        Exception? error;

        // Act
        try
        {
            await clock.WaitForTimerAsync(TimeSpan.FromSeconds(35), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(34));
            Assert.False(pending.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            error = await outcome.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            await cancellation.CancelAsync();
            await outcome;
        }

        // Assert
        Assert.IsType<TimeoutException>(error);
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies actual RTSP status and TLS failures are distinguished without classifying or exposing URL tokens.</summary>
    [Theory]
    [InlineData("[rtsp @ 0x10] method OPTIONS failed: 401 Unauthorized", "private-token", "rejected")]
    [InlineData("[tls @ 0x10] Failed to read handshake response", "private-401-token", "TLS connection failed")]
    [InlineData("[tls @ 0x10] Failed to read handshake response", "private-403-token", "TLS connection failed")]
    [InlineData("[tls @ 0x10] Failed to read handshake response", "private-404-token", "TLS connection failed")]
    public async Task Read_TerminalError_UsesDiagnosticNotToken(string diagnostic, string streamToken, string expectedMessage)
    {
        // Arrange
        var source = new Uri($"rtsps://protect.test/{streamToken}?enableSrtp");
        var stderr = new string('x', 30_000) + $"\n{diagnostic}\nError opening input file {source.AbsoluteUri}.";
        var factory = new CameraProcessFactory(VideoPacket(), error: stderr, hold: false);
        var request = UniFiProtectDevice.CreateAcquisitionRequest(source);
        await using var lease = await new NetworkStreamAcquisition(factory).OpenAsync(request, TestContext.Current.CancellationToken);
        await lease.Stream.ReadExactlyAsync(new byte[VideoPacket().Length], TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(async () => await lease.Stream.ReadExactlyAsync(new byte[1], TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<MediaProcessException>(exception);
        Assert.Contains(expectedMessage, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(streamToken, failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(streamToken, failure.Diagnostics!, StringComparison.Ordinal);
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Creates a synthetic video PES packet with random-access signaling.</summary>
    internal static byte[] VideoPacket(byte videoType = 0x1b)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = 0x41;
        packet[3] = 0x30;
        packet[4] = 1;
        packet[5] = 0x40;
        packet[8] = 1;
        packet[9] = 0xe0;
        packet[12] = 0x80;
        packet[17] = 1;
        packet[18] = 0x65;
        var association = TablePacket(0, [0x00, 0xb0, 0x0d, 0, 1, 0xc1, 0, 0, 0, 1, 0xf0, 0]);
        var map = TablePacket(0x1000, [2, 0xb0, 0x12, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0, videoType, 0xe1, 0, 0xf0, 0]);
        return [.. association, .. map, .. packet];
    }

    private static byte[] TablePacket(int pid, byte[] section)
    {
        var crc = uint.MaxValue;
        foreach (var value in section)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04c11db7u : 0);
            }
        }
        var packet = Enumerable.Repeat((byte)0xff, 188).ToArray();
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | pid >> 8);
        packet[2] = (byte)pid;
        packet[3] = 0x10;
        packet[4] = 0;
        section.CopyTo(packet, 5);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(5 + section.Length), crc);
        return packet;
    }

    /// <summary>Verifies codec-copy readiness accepts H.264/HEVC but rejects private-data video declarations.</summary>
    [Theory]
    [InlineData(0x1b, true)]
    [InlineData(0x24, true)]
    [InlineData(0x06, false)]
    public async Task Open_ChecksDeclaredVideoCodec(int videoType, bool supported)
    {
        // Arrange
        var factory = new CameraProcessFactory(VideoPacket((byte)videoType), hold: false);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            var request = UniFiProtectDevice.CreateAcquisitionRequest(new Uri("rtsps://protect.test/token"));
            await using var lease = await new NetworkStreamAcquisition(factory).OpenAsync(request, TestContext.Current.CancellationToken);
        });

        // Assert
        if (supported)
        {
            Assert.Null(exception);
        }
        else
        {
            Assert.Contains("codec", Assert.IsType<NotSupportedException>(exception).Message, StringComparison.OrdinalIgnoreCase);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Transfers a synthetic media process to the acquisition component.</summary>
    internal sealed class CameraProcessFactory(byte[] payload, string error = "", bool hold = true, bool owned = false, bool tlsSupported = true, bool schannel = false) : IMediaProcessFactory
    {
        /// <summary>Gets the process-ownership handoff signal.</summary>
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Gets an exit signal that survives production disposal of the original wrapper.</summary>
        internal Task Exited { get; private set; } = Task.CompletedTask;
        /// <summary>Gets the actual acquisition request.</summary>
        internal MediaProcessRequest? Request { get; private set; }
        /// <summary>Gets how many times the acquisition checked TLS support.</summary>
        internal int ProbeCount { get; private set; }
        /// <summary>Gets or sets whether the current fixture build reports the TLS options.</summary>
        internal bool TlsSupported { get; set; } = tlsSupported;
        /// <summary>Gets or sets whether the current fixture build reports the Schannel backend.</summary>
        internal bool UsesSchannel { get; set; } = schannel;

        /// <inheritdoc />
        public Process Start(MediaProcessRequest request)
        {
            Request = request;
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Lineup.TestSupport.FakeFFmpeg", configuration, "Lineup.TestSupport.FakeFFmpeg.dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var probe = request.Arguments.Contains("demuxer=rtsp");
            if (probe)
            {
                ProbeCount++;
            }
            var help = System.Text.Encoding.UTF8.GetBytes(TlsSupported ? "-tls_verify -verifyhost -ca_file " : "No RTSP TLS options");
            var arguments = probe
                ? new[] { path, "camera-source", Convert.ToBase64String(help), UsesSchannel ? "configuration: --enable-schannel" : "", "0", "exit" }
                : new[] { path, "camera-source", Convert.ToBase64String(payload), error, 0.ToString(CultureInfo.InvariantCulture), hold ? "hold" : "exit" };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
            var process = (owned ? OwnedMediaProcess.Start(start) : Process.Start(start)) ?? throw new InvalidOperationException("The camera media fixture did not start.");
            Exited = TestProcessSupport.ObserveExit(process);
            if (!probe)
            {
                Started.TrySetResult();
            }
            return process;
        }
    }

    /// <summary>Verifies an incompatible build never receives the private URL and a retry can use the replacement build.</summary>
    [Theory]
    [InlineData(false, "pinned Jellyfin FFmpeg")]
    [InlineData(true, "operating-system store")]
    public async Task Open_FailedTlsPreflight_ReprobesAfterBuildReplacement(bool schannel, string expectedMessage)
    {
        // Arrange
        var factory = new CameraProcessFactory(VideoPacket(), hold: false, tlsSupported: schannel, schannel: schannel);
        var acquisition = new NetworkStreamAcquisition(factory);
        var source = new Uri("rtsps://protect.test/private-token");
        var request = UniFiProtectDevice.CreateAcquisitionRequest(source, schannel ? "ca.pem" : null);
        var cancellationToken = TestContext.Current.CancellationToken;
        if (schannel)
        {
            await using var initial = await acquisition.OpenAsync(UniFiProtectDevice.CreateAcquisitionRequest(source), cancellationToken);
        }

        // Act
        var exception = await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await using var unexpected = await acquisition.OpenAsync(request, cancellationToken);
        });

        // Assert
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
        Assert.Contains("demuxer=rtsp", factory.Request!.Arguments);
        Assert.DoesNotContain(factory.Request.Arguments, argument => argument.Contains("private-token", StringComparison.Ordinal));
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        // Act
        var probesBeforeReplacement = factory.ProbeCount;
        factory.TlsSupported = true;
        factory.UsesSchannel = false;
        await using var lease = await acquisition.OpenAsync(request, cancellationToken);

        // Assert
        Assert.Equal(probesBeforeReplacement + 1, factory.ProbeCount);
        Assert.Contains(source.AbsoluteUri, factory.Request!.Arguments);
        Assert.Equal(schannel, factory.Request.Arguments.Contains("-ca_file"));
    }

    /// <summary>Verifies explicit bypass ignores PEM settings, retains RTSPS and cannot weaken another acquisition sharing the component.</summary>
    [Fact]
    public async Task Open_OptIn_IgnoresPemWithoutChangingNextAcquisition()
    {
        // Arrange
        var factory = new CameraProcessFactory(VideoPacket(), schannel: true);
        var acquisition = new NetworkStreamAcquisition(factory);
        var source = new Uri("rtsps://protect.test/private-token?enableSrtp");

        // Act
        var bypass = UniFiProtectDevice.CreateAcquisitionRequest(source, "unused.pem", skipCertificateValidation: true);
        await using (var lease = await acquisition.OpenAsync(bypass, TestContext.Current.CancellationToken))
        {
            // Assert
            var arguments = factory.Request!.Arguments.ToArray();
            Assert.Equal("0", arguments[Array.IndexOf(arguments, "-tls_verify") + 1]);
            Assert.DoesNotContain("-verifyhost", arguments);
            Assert.DoesNotContain("-ca_file", arguments);
            Assert.Contains(source.AbsoluteUri, arguments);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Act
        await using (var lease = await acquisition.OpenAsync(UniFiProtectDevice.CreateAcquisitionRequest(source), TestContext.Current.CancellationToken))
        {
            // Assert
            var arguments = factory.Request!.Arguments.ToArray();
            Assert.Equal("1", arguments[Array.IndexOf(arguments, "-tls_verify") + 1]);
            Assert.Equal("protect.test", arguments[Array.IndexOf(arguments, "-verifyhost") + 1]);
            Assert.Equal(1, factory.ProbeCount);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
