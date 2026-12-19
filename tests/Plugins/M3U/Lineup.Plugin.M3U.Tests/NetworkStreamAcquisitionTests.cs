using System.Diagnostics;
using System.Globalization;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.TestSupport;
using Xunit;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Verifies provider-neutral network acquisition arguments, readiness, redaction, deadlines and process cleanup.</summary>
public sealed class NetworkStreamAcquisitionTests
{
    /// <summary>Verifies an HTTP source retains its validated prefix, restricts nested protocols and forwards the HTTP identity.</summary>
    [Fact]
    public async Task Open_Http_PreservesPrefixAndRestrictsProtocols()
    {
        // Arrange
        var transport = MediaPacket();
        var factory = new NetworkProcessFactory(transport, owned: true);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var request = new NetworkStreamRequest
        {
            Source = new Uri("http://iptv.test/live/news.m3u8?token=secret"),
            UserAgent = "Lineup/3",
            Headers = new Dictionary<string, string> { ["Referer"] = "https://site.test/" }
        };

        // Act
        await using (var lease = await new NetworkStreamAcquisition(factory).OpenAsync(request, startup.Token))
        {
            await startup.CancelAsync();
            var actual = new byte[transport.Length];
            await lease.Stream.ReadExactlyAsync(actual, TestContext.Current.CancellationToken);

            // Assert
            var arguments = factory.Request!.Arguments.ToArray();
            Assert.Equal(transport, actual);
            Assert.Equal("video/mp2t", lease.ContentType);
            Assert.Single(lease.ResourceIds);
            Assert.False(factory.Exited.IsCompleted);
            Assert.Equal("http,https,tls,tcp,crypto", ValueAfter(arguments, "-protocol_whitelist"));
            Assert.Equal("Lineup/3", ValueAfter(arguments, "-user_agent"));
            Assert.Equal("Referer: https://site.test/\r\n", ValueAfter(arguments, "-headers"));
            Assert.Equal(request.Source.AbsoluteUri, ValueAfter(arguments, "-i"));
            Assert.Equal("copy", ValueAfter(arguments, "-c"));
            Assert.Contains("0:v:0?", arguments);
            Assert.Contains("0:a?", arguments);
            Assert.DoesNotContain("-tls_verify", arguments);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies scheme-specific input options, bounded UDP buffering, and TLS verification without a pinned host for secure schemes.</summary>
    [Theory]
    [InlineData("https://iptv.test/a.ts", true, "http,https,tls,tcp,crypto", "-reconnect", true)]
    [InlineData("https://iptv.test/a.ts", false, "http,https,tls,tcp,crypto", "-reconnect", false)]
    [InlineData("rtsp://camera.test/stream", true, "rtsp,rtsps,rtp,udp,tcp,tls", "-rtsp_transport", false)]
    [InlineData("rtsps://camera.test/stream", true, "rtsp,rtsps,rtp,udp,tcp,tls", "-rtsp_transport", true)]
    [InlineData("rtsps://camera.test/stream", false, "rtsp,rtsps,rtp,udp,tcp,tls", "-rtsp_transport", false)]
    [InlineData("udp://239.0.0.1:1234", true, "udp", "-overrun_nonfatal", false)]
    [InlineData("rtp://239.0.0.1:5004", true, "rtp,udp", "-i", false)]
    public async Task Open_Scheme_UsesProtocolSpecificOptions(string source, bool verify, string whitelist, string option, bool expectsVerification)
    {
        // Arrange
        var factory = new NetworkProcessFactory(MediaPacket(), hold: false);
        var request = new NetworkStreamRequest { Source = new Uri(source), VerifyTlsCertificates = verify };

        // Act
        await using (await new NetworkStreamAcquisition(factory).OpenAsync(request, TestContext.Current.CancellationToken))
        {
            // Assert
            var arguments = factory.Request!.Arguments.ToArray();
            Assert.Equal(whitelist, ValueAfter(arguments, "-protocol_whitelist"));
            Assert.Contains(option, arguments);
            Assert.Equal(expectsVerification, arguments.Contains("-tls_verify"));
            Assert.DoesNotContain("-verifyhost", arguments);
            Assert.DoesNotContain("-ca_file", arguments);
            Assert.DoesNotContain("-bsf:v:0", arguments);
            Assert.Empty(factory.ProbeTopics);
            if (option == "-overrun_nonfatal")
            {
                Assert.Equal("50000", ValueAfter(arguments, "-fifo_size"));
            }
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies custom trust probes the relevant TLS options without pinning redirected HTTPS connections.</summary>
    [Theory]
    [InlineData("https://iptv.test/a.ts", "protocol=tls")]
    [InlineData("rtsps://camera.test/a", "demuxer=rtsp")]
    [InlineData("http://iptv.test/a.ts", null)]
    public async Task Open_CustomCa_UsesOnlyOnSecureInputs(string source, string? probeTopic)
    {
        // Arrange
        var factory = new NetworkProcessFactory(MediaPacket(), hold: false);
        var request = new NetworkStreamRequest { Source = new Uri(source), CertificateAuthorityFile = "custom-ca.pem" };

        // Act
        await using var lease = await new NetworkStreamAcquisition(factory).OpenAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var arguments = factory.Request!.Arguments.ToArray();
        Assert.DoesNotContain("-verifyhost", arguments);
        if (probeTopic is null)
        {
            Assert.Empty(factory.ProbeTopics);
            Assert.DoesNotContain("-ca_file", arguments);
        }
        else
        {
            Assert.Equal(probeTopic, Assert.Single(factory.ProbeTopics));
            Assert.Equal("custom-ca.pem", ValueAfter(arguments, "-ca_file"));
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies unsafe sources and header injection fail before any process is launched.</summary>
    [Theory]
    [InlineData("file:///etc/passwd", null, null)]
    [InlineData("concat:http://a.test/1|http://a.test/2", null, null)]
    [InlineData("http://iptv.test/a.ts#fragment", null, null)]
    [InlineData("http://iptv.test/a.ts", "Agent\r\nX-Injected: 1", null)]
    [InlineData("http://iptv.test/a.ts", null, "value\nX-Injected: 1")]
    public async Task Open_UnsafeRequest_ThrowsBeforeLaunch(string source, string? userAgent, string? headerValue)
    {
        // Arrange
        var factory = new NetworkProcessFactory(MediaPacket(), hold: false);
        var request = new NetworkStreamRequest
        {
            Source = new Uri(source),
            UserAgent = userAgent,
            Headers = headerValue is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["X-Token"] = headerValue }
        };

        // Act
        var exception = await Record.ExceptionAsync(async () => await new NetworkStreamAcquisition(factory).OpenAsync(request, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<ArgumentException>(exception);
        Assert.Null(factory.Request);
    }

    /// <summary>Verifies credential-bearing stderr is mapped to a safe reason and the exited process is reaped.</summary>
    [Theory]
    [InlineData("[http @ 0x10] HTTP error 404 Not Found", "not found")]
    [InlineData("Server returned 403 Forbidden", "rejected")]
    public async Task Read_TerminalError_RedactsSourceAndReaps(string diagnostic, string expectedMessage)
    {
        // Arrange
        var factory = new NetworkProcessFactory(MediaPacket(), error: $"{diagnostic}\nError opening input file http://iptv.test/live?token=private-token.", hold: false);
        await using var lease = await new NetworkStreamAcquisition(factory).OpenAsync(
            new NetworkStreamRequest { Source = new Uri("http://iptv.test/live?token=private-token") },
            TestContext.Current.CancellationToken);
        await lease.Stream.ReadExactlyAsync(new byte[MediaPacket().Length], TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(async () => await lease.Stream.ReadExactlyAsync(new byte[1], TestContext.Current.CancellationToken));

        // Assert
        var failure = Assert.IsType<MediaProcessException>(exception);
        Assert.Contains(expectedMessage, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", failure.Diagnostics!, StringComparison.Ordinal);
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies output without random-access media on the first track cannot publish a healthy stream.</summary>
    [Fact]
    public async Task Open_NoRandomAccessMedia_FailsAndReaps()
    {
        // Arrange
        var transport = MediaPacket();
        transport[5] = 0;
        var factory = new NetworkProcessFactory(transport, hold: false);

        // Act
        var exception = await Record.ExceptionAsync(async () => await new NetworkStreamAcquisition(factory).OpenAsync(
            new NetworkStreamRequest { Source = new Uri("http://iptv.test/private-token.ts") },
            TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<MediaProcessException>(exception);
        Assert.DoesNotContain("private-token", exception.ToString(), StringComparison.Ordinal);
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies the bounded startup deadline with deterministic clock ordering and process cleanup.</summary>
    [Fact]
    public async Task Open_StalledStartup_UsesBoundedDeadline()
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var factory = new NetworkProcessFactory([]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = new NetworkStreamAcquisition(factory, clock)
            .OpenAsync(new NetworkStreamRequest { Source = new Uri("udp://239.0.0.1:1234") }, cancellation.Token)
            .AsTask();
        var outcome = Record.ExceptionAsync(async () => { await using var lease = await pending; }).AsTask();
        Exception? error;

        // Act
        try
        {
            await clock.WaitForTimerAsync(NetworkStreamAcquisition.StartupTimeout, TestContext.Current.CancellationToken);
            clock.Advance(NetworkStreamAcquisition.StartupTimeout - TimeSpan.FromSeconds(1));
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

    private static string ValueAfter(string[] arguments, string option) => arguments[Array.IndexOf(arguments, option) + 1];

    /// <summary>Creates one PES packet on the first output PID with random-access signaling.</summary>
    private static byte[] MediaPacket()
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
        return packet;
    }

    /// <summary>Transfers a synthetic media process to the acquisition component.</summary>
    private sealed class NetworkProcessFactory(byte[] payload, string error = "", bool hold = true, bool owned = false) : IMediaProcessFactory
    {
        /// <summary>Gets an exit signal that survives production disposal of the original wrapper.</summary>
        internal Task Exited { get; private set; } = Task.CompletedTask;

        /// <summary>Gets the actual acquisition request.</summary>
        internal MediaProcessRequest? Request { get; private set; }

        /// <summary>Gets the FFmpeg help topics probed before media acquisition.</summary>
        internal List<string> ProbeTopics { get; } = [];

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
            var isProbe = request.Arguments[0] == "-h";
            if (isProbe)
            {
                ProbeTopics.Add(request.Arguments[1]);
            }
            var output = isProbe ? "-tls_verify -ca_file "u8.ToArray() : payload;
            foreach (var argument in new[] { path, "camera-source", Convert.ToBase64String(output), isProbe ? "" : error, 0.ToString(CultureInfo.InvariantCulture), hold && !isProbe ? "hold" : "exit" })
            {
                start.ArgumentList.Add(argument);
            }
            var process = (owned ? OwnedMediaProcess.Start(start) : Process.Start(start)) ?? throw new InvalidOperationException("The network media fixture did not start.");
            Exited = TestProcessSupport.ObserveExit(process);
            return process;
        }
    }
}
