using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Lineup.Core.Streaming.FFmpeg;
using Xunit;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Optionally verifies native FFmpeg RTSPS certificate behavior against a test-owned loopback TLS endpoint, never a camera.</summary>
public sealed class NativeRtspTlsTests
{
    /// <summary>Verifies native certificate enforcement and explicit bypass of unknown issuers and mismatched hostnames.</summary>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task NativeTls_EnforcesTrustAndHostname(bool trusted, bool matchingName, bool skipCertificateValidation)
    {
        // Arrange
        var executable = Environment.GetEnvironmentVariable("LINEUP_TEST_PROTECT_FFMPEG");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(executable), "Set LINEUP_TEST_PROTECT_FFMPEG to the pinned Jellyfin FFmpeg executable for synthetic loopback TLS checks.");
        Assert.SkipWhen(OperatingSystem.IsWindows() && trusted && !skipCertificateValidation,
            "The pinned Windows Schannel build requires OS trust and does not support a test-scoped PEM CA; no OS roots are installed by tests.");
        Assert.True(File.Exists(executable));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Protect test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var names = new SubjectAlternativeNameBuilder();
        if (matchingName)
        {
            names.AddIpAddress(IPAddress.Loopback);
        }
        else
        {
            names.AddDnsName("not-the-console.invalid");
        }
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.Exportable : X509KeyStorageFlags.EphemeralKeySet);
        using var otherKey = RSA.Create(2048);
        using var other = new CertificateRequest("CN=Other CA", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var directory = Directory.CreateTempSubdirectory("lineup-protect-tls-");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var server = ObserveRequestAsync(listener, certificate, lifetime.Token);
        try
        {
            var caFile = Path.Combine(directory.FullName, "ca.pem");
            await File.WriteAllTextAsync(caFile, (trusted ? certificate : other).ExportCertificatePem(), lifetime.Token);
            var acquisition = new NetworkStreamAcquisition(new NativeFactory(executable!));
            var mediaRequest = UniFiProtectDevice.CreateAcquisitionRequest(new Uri($"rtsps://127.0.0.1:{endpoint.Port}/private-test-token?enableSrtp"),
                OperatingSystem.IsWindows() ? null : caFile, skipCertificateValidation);

            // Act
            var exception = await Record.ExceptionAsync(async () =>
            {
                await using var lease = await acquisition.OpenAsync(mediaRequest, lifetime.Token);
            });
            var observed = await server.WaitAsync(lifetime.Token);

            // Assert
            var failure = Assert.IsType<MediaProcessException>(exception);
            Assert.DoesNotContain("private-test-token", failure.ToString(), StringComparison.Ordinal);
            if (skipCertificateValidation || trusted && matchingName)
            {
                Assert.True(observed.Request is not null, observed.Error);
                Assert.StartsWith("OPTIONS ", observed.Request, StringComparison.Ordinal);
                Assert.Contains("rejected", failure.Message, StringComparison.Ordinal);
            }
            else
            {
                Assert.Null(observed.Request);
                Assert.Contains("TLS", failure.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            listener.Stop();
            await Record.ExceptionAsync(() => server);
            directory.Delete(recursive: true);
        }
    }

    private static async Task<(string? Request, string? Error)> ObserveRequestAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var tls = new SslStream(connection.GetStream());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, cancellationToken);
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            var request = await reader.ReadLineAsync(cancellationToken);
            if (request is null)
            {
                return (null, "The TLS peer closed without sending an RTSP request.");
            }
            var sequence = "1";
            while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } header)
            {
                if (header.StartsWith("CSeq:", StringComparison.OrdinalIgnoreCase))
                {
                    sequence = header[5..].Trim();
                }
            }
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 401 Unauthorized\r\nCSeq: {sequence}\r\nContent-Length: 0\r\n\r\n"), cancellationToken);
            await tls.FlushAsync(cancellationToken);
            return (request, null);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException)
        {
            return (null, exception.ToString());
        }
    }

    private sealed class NativeFactory(string executable) : IMediaProcessFactory
    {
        private readonly MediaProcessFactory _factory = new();
        /// <inheritdoc />
        public Process Start(MediaProcessRequest request) => _factory.Start(request with { FileName = executable });
    }
}
