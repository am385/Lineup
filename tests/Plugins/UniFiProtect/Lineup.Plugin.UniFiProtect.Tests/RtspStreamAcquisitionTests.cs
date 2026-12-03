using System.Diagnostics;
using System.Globalization;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.TestSupport;
using Xunit;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Verifies owned RTSPS bridge readiness, prefix preservation, cancellation, safe errors and process cleanup without a console.</summary>
public sealed class RtspStreamAcquisitionTests
{
    /// <summary>Verifies required random-access video is retained and successful startup does not bind the media lifetime to its token.</summary>
    [Fact]
    public async Task Open_VideoOnly_PreservesPrefixAndEstablishedLifetime()
    {
        // Arrange
        var transport = VideoPacket();
        var factory = new CameraProcessFactory(transport, owned: true);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var acquisition = new RtspStreamAcquisition(factory);

        // Act
        await using (var lease = await acquisition.OpenAsync(new Uri("rtsps://protect.test:7441/secret-token?enableSrtp"), null, startup.Token))
        {
            await startup.CancelAsync();
            var actual = new byte[transport.Length];
            await lease.Stream.ReadExactlyAsync(actual, TestContext.Current.CancellationToken);

            // Assert
            Assert.Equal(transport, actual);
            Assert.Equal("video/mp2t", lease.ContentType);
            Assert.Single(lease.ResourceIds);
            Assert.False(factory.Exited.IsCompleted);
            Assert.Contains("-tls_verify", factory.Request!.Arguments);
            Assert.Contains("rtsps://protect.test:7441/secret-token?enableSrtp", factory.Request.Arguments);
            Assert.Contains("0:v:0", factory.Request.Arguments);
            Assert.Contains("0:a?", factory.Request.Arguments);
            Assert.Equal("copy", factory.Request.Arguments[factory.Request.Arguments.ToList().IndexOf("-c") + 1]);
            Assert.Equal("dump_extra=freq=all", factory.Request.Arguments[factory.Request.Arguments.ToList().IndexOf("-bsf:v:0") + 1]);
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
            await new RtspStreamAcquisition(factory).OpenAsync(new Uri("rtsps://protect.test/secret-token"), null, TestContext.Current.CancellationToken));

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
        var pending = new RtspStreamAcquisition(factory).OpenAsync(new Uri("rtsps://protect.test/secret-token"), null, cancellation.Token).AsTask();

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
        var pending = new RtspStreamAcquisition(factory, clock).OpenAsync(new Uri("rtsps://protect.test/token"), null, cancellation.Token).AsTask();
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

    /// <summary>Verifies token-bearing stderr is drained but never appears in terminal exceptions or structured diagnostics.</summary>
    [Fact]
    public async Task Read_TerminalError_RedactsTokenAndReaps()
    {
        // Arrange
        var factory = new CameraProcessFactory(VideoPacket(), error: new string('x', 30_000) + "\n401 rtsps://protect.test/private-token?enableSrtp", hold: false);
        await using var lease = await new RtspStreamAcquisition(factory).OpenAsync(new Uri("rtsps://protect.test/private-token"), null, TestContext.Current.CancellationToken);
        await lease.Stream.ReadExactlyAsync(new byte[VideoPacket().Length], TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(async () => await lease.Stream.ReadExactlyAsync(new byte[1], TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<MediaProcessException>(exception);
        Assert.Contains("rejected", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", failure.Diagnostics!, StringComparison.Ordinal);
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
            await using var lease = await new RtspStreamAcquisition(factory).OpenAsync(new Uri("rtsps://protect.test/token"), null, TestContext.Current.CancellationToken);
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
            var help = System.Text.Encoding.UTF8.GetBytes(tlsSupported ? "-tls_verify -verifyhost -ca_file " : "No RTSP TLS options");
            var arguments = probe
                ? new[] { path, "camera-source", Convert.ToBase64String(help), schannel ? "configuration: --enable-schannel" : "", "0", "exit" }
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

    /// <summary>Verifies unsupported FFmpeg builds fail before any process receives the private stream URL.</summary>
    [Fact]
    public async Task Open_MissingTlsOptions_DoesNotLaunchTokenizedInput()
    {
        // Arrange
        var factory = new CameraProcessFactory([], tlsSupported: false);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await new RtspStreamAcquisition(factory).OpenAsync(new Uri("rtsps://protect.test/private-token"), null, TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("pinned Jellyfin FFmpeg", Assert.IsType<NotSupportedException>(exception).Message, StringComparison.Ordinal);
        Assert.Contains("demuxer=rtsp", factory.Request!.Arguments);
        Assert.DoesNotContain(factory.Request.Arguments, argument => argument.Contains("private-token", StringComparison.Ordinal));
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies Schannel's unsupported custom-CA mode is explicit rather than silently ignoring console-scoped trust.</summary>
    [Fact]
    public async Task Open_SchannelWithPem_FailsBeforeLaunchingTokenizedInput()
    {
        // Arrange
        var factory = new CameraProcessFactory([], schannel: true);

        // Act
        var exception = await Record.ExceptionAsync(async () =>
            await new RtspStreamAcquisition(factory).OpenAsync(new Uri("rtsps://protect.test/private-token"), "ca.pem", TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("operating-system store", Assert.IsType<NotSupportedException>(exception).Message, StringComparison.Ordinal);
        Assert.Contains("demuxer=rtsp", factory.Request!.Arguments);
        Assert.DoesNotContain(factory.Request.Arguments, argument => argument.Contains("private-token", StringComparison.Ordinal));
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies explicit bypass ignores PEM settings, retains RTSPS and cannot weaken another acquisition sharing the component.</summary>
    [Fact]
    public async Task Open_OptIn_IgnoresPemWithoutChangingNextAcquisition()
    {
        // Arrange
        var factory = new CameraProcessFactory(VideoPacket(), schannel: true);
        var acquisition = new RtspStreamAcquisition(factory);
        var source = new Uri("rtsps://protect.test/private-token?enableSrtp");

        // Act
        await using (var lease = await acquisition.OpenAsync(source, "unused.pem", TestContext.Current.CancellationToken, skipCertificateValidation: true))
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
        await using (var lease = await acquisition.OpenAsync(source, null, TestContext.Current.CancellationToken))
        {
            // Assert
            var arguments = factory.Request!.Arguments.ToArray();
            Assert.Equal("1", arguments[Array.IndexOf(arguments, "-tls_verify") + 1]);
            Assert.Equal("protect.test", arguments[Array.IndexOf(arguments, "-verifyhost") + 1]);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
