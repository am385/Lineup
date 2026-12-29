using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.Plugin.LineupLink.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Verifies local-only Protect discovery, stable numbering, configuration and truthful telemetry.</summary>
public sealed class ProtectTests
{
    private static readonly UniFiProtectConfiguration _configuration = new() { BaseUrl = "https://protect.test", ApiKey = "private-api-key" };

    /// <summary>Verifies discovery and stream retrieval are local, read-only and use separated authentication.</summary>
    [Fact]
    public async Task Discovery_UsesOfficialLocalApi_WithoutCreatingStreams()
    {
        // Arrange
        using var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("protect.test", request.RequestUri!.Host);
            Assert.Equal("private-api-key", Assert.Single(request.Headers.GetValues("X-API-KEY")));
            return Json(request.RequestUri.AbsolutePath.EndsWith("meta/info", StringComparison.Ordinal) ? """{"applicationVersion":"7.1.87"}""" :
                request.RequestUri.AbsolutePath.EndsWith("rtsps-stream", StringComparison.Ordinal) ? """{"high":"rtsps://protect.test:7441/secret-token?enableSrtp","low":null}""" :
                """[{"id":"camera-1","name":"Front","state":"DISCONNECTED"}]""");
        });
        using var client = new UniFiProtectClient(_configuration, handler);

        // Act
        var version = await client.GetVersionAsync(TestContext.Current.CancellationToken);
        var cameras = await client.GetCamerasAsync(TestContext.Current.CancellationToken);
        var stream = await client.GetStreamAsync("camera-1", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("7.1.87", version);
        Assert.Equal("DISCONNECTED", Assert.Single(cameras).State);
        Assert.Equal("rtsps", stream.Scheme);
        Assert.Equal(7441, stream.Port);
        Assert.Equal("?enableSrtp", stream.Query);
    }

    /// <summary>Verifies probing uses the official console name, with a generic suggestion only for null or blank names.</summary>
    [Theory]
    [InlineData("Home Console", "Home Console")]
    [InlineData(" Home Console ", "Home Console")]
    [InlineData(null, "UniFi Protect")]
    [InlineData("", "UniFi Protect")]
    [InlineData("   ", "UniFi Protect")]
    public async Task Probe_ReadsConsoleName_AndFallsBackWhenUnset(string? name, string expectedName)
    {
        // Arrange
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        using var directory = new TestDirectory();
        var paths = new List<string>();
        var driver = new UniFiProtectDriver(new ProtectChannelNumbers(directory.Path), new NetworkStreamAcquisition(new RejectMedia()), configuration =>
            new UniFiProtectClient(configuration, new Handler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https", request.RequestUri!.Scheme);
                Assert.Equal("protect.test", request.RequestUri.Host);
                Assert.Equal("private-api-key", Assert.Single(request.Headers.GetValues("X-API-KEY")));
                var path = request.RequestUri.AbsolutePath;
                paths.Add(path);
                return Json(path switch
                {
                    "/proxy/protect/integration/v1/meta/info" => """{"applicationVersion":"7.1.87"}""",
                    "/proxy/protect/integration/v1/cameras" => """[{"id":"a","name":"Front","state":"CONNECTED"}]""",
                    "/proxy/protect/integration/v1/nvrs" => JsonSerializer.Serialize(new { name }),
                    _ => throw new InvalidOperationException("The probe made an unexpected request.")
                });
            })));
        var configuration = new AdapterConfiguration(driver.Kind, JsonSerializer.SerializeToElement(_configuration));

        // Act
        var result = await driver.ProbeAsync(configuration, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expectedName, result.SuggestedName);
        Assert.Equal(string.IsNullOrWhiteSpace(name) ? "Not provided by Protect" : expectedName, Assert.Single(result.Details, detail => detail.Label == "Console name").Value);
        Assert.Equal("7.1.87", Assert.Single(result.Details, detail => detail.Label == "Protect version").Value);
        Assert.Equal("1", Assert.Single(result.Details, detail => detail.Label == "Cameras").Value);
        Assert.Equal(new[] { "/proxy/protect/integration/v1/meta/info", "/proxy/protect/integration/v1/cameras", "/proxy/protect/integration/v1/nvrs" }, paths);
    }

    /// <summary>Verifies invalid NVR responses do not silently become generic console names.</summary>
    [Theory]
    [InlineData("invalid-json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"name":42}""")]
    public async Task ConsoleName_MalformedResponse_FailsExplicitly(string body)
    {
        // Arrange
        using var client = new UniFiProtectClient(_configuration, new Handler(_ => Json(body)));

        // Act
        var exception = await Record.ExceptionAsync(() => client.GetConsoleNameAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(exception);
    }

    /// <summary>Verifies NVR authorization and availability failures fail the probe without exposing response bodies or pretending the name is absent.</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task Probe_NvrFailure_IsExplicitAndSafe(int status)
    {
        // Arrange
        using var directory = new TestDirectory();
        var driver = new UniFiProtectDriver(new ProtectChannelNumbers(directory.Path), new NetworkStreamAcquisition(new RejectMedia()), configuration =>
            new UniFiProtectClient(configuration, new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/nvrs", StringComparison.Ordinal)
                ? new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("private-api-key and token") }
                : Json(request.RequestUri.AbsolutePath.EndsWith("meta/info", StringComparison.Ordinal) ? """{"applicationVersion":"7.1.87"}""" : "[]"))));
        var configuration = new AdapterConfiguration(driver.Kind, JsonSerializer.SerializeToElement(_configuration));

        // Act
        var exception = await Record.ExceptionAsync(async () => await driver.ProbeAsync(configuration, TestContext.Current.CancellationToken));

        // Assert
        Assert.NotNull(exception);
        Assert.Contains(status.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-api-key", exception.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Verifies disabled, malformed, insecure and non-console URLs fail without disclosing tokens.</summary>
    [Theory]
    [InlineData("""{"high":null}""", false)]
    [InlineData("""{"high":"rtsp://protect.test/secret-token"}""", false)]
    [InlineData("""{"high":"rtsps://different.test/secret-token"}""", false)]
    [InlineData("""{"high":"rtsps://user:password@protect.test/secret-token"}""", false)]
    [InlineData("""{"high":null}""", true)]
    [InlineData("""{"high":"rtsp://protect.test/secret-token"}""", true)]
    [InlineData("""{"high":"rtsps://different.test/secret-token"}""", true)]
    [InlineData("""{"high":"rtsps://user:password@protect.test/secret-token"}""", true)]
    public async Task Stream_InvalidOrDisabled_DoesNotDiscloseCredentials(string response, bool skipCertificateValidation)
    {
        // Arrange
        using var handler = new Handler(_ => Json(response));
        using var client = new UniFiProtectClient(_configuration with { SkipCertificateValidation = skipCertificateValidation }, handler);

        // Act
        var error = await Record.ExceptionAsync(() => client.GetStreamAsync("camera", TestContext.Current.CancellationToken));

        // Assert
        Assert.NotNull(error);
        Assert.DoesNotContain("secret-token", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("password", error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Verifies API failures do not expose response bodies containing secrets.</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task ApiFailure_IsExplicitAndSafe(int status)
    {
        // Arrange
        using var handler = new Handler(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("private-api-key and token") });
        using var client = new UniFiProtectClient(_configuration, handler);

        // Act
        var exception = await Record.ExceptionAsync(() => client.GetVersionAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.NotNull(exception);
        Assert.Contains(status.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-api-key", exception.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Verifies malformed inventories fail rather than removing saved camera assignments.</summary>
    [Theory]
    [InlineData("invalid-json")]
    [InlineData("{}")]
    [InlineData("""[{"id":"x","state":"CONNECTED"},{"id":"x","state":"CONNECTED"}]""")]
    public async Task Discovery_MalformedInventory_FailsExplicitly(string body)
    {
        // Arrange
        using var client = new UniFiProtectClient(_configuration, new Handler(_ => Json(body)));

        // Act
        var exception = await Record.ExceptionAsync(() => client.GetCamerasAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(exception);
    }

    /// <summary>Verifies explicit certificate trust is local, rejects hostname mismatches and never follows redirects.</summary>
    [Fact]
    public void Certificates_ExplicitCa_DoesNotBypassHostnameOrTrust()
    {
        // Arrange
        using var directory = new TestDirectory();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=protect.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var trusted = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var otherKey = RSA.Create(2048);
        using var untrusted = new CertificateRequest("CN=other.test", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = System.IO.Path.Combine(directory.Path, "ca.pem");
        File.WriteAllText(path, trusted.ExportCertificatePem());
        using var handler = UniFiProtectClient.CreateHandler(_configuration with { CertificateAuthorityFile = path });
        using var message = new HttpRequestMessage(HttpMethod.Get, "https://protect.test");

        // Act
        var trustedResult = handler.ServerCertificateCustomValidationCallback!(message, trusted, null, SslPolicyErrors.RemoteCertificateChainErrors);
        var wrongHost = handler.ServerCertificateCustomValidationCallback(message, trusted, null, SslPolicyErrors.RemoteCertificateNameMismatch);
        var wrongRoot = handler.ServerCertificateCustomValidationCallback(message, untrusted, null, SslPolicyErrors.RemoteCertificateChainErrors);

        // Assert
        Assert.False(handler.AllowAutoRedirect);
        Assert.True(trustedResult);
        Assert.False(wrongHost);
        Assert.False(wrongRoot);
    }

    /// <summary>Verifies bypassing an untrusted, mismatched certificate is explicit, console-scoped and ignores unused CA files.</summary>
    [Fact]
    public void Certificates_OptIn_IsScopedAndOverridesCaFiles()
    {
        // Arrange
        using var directory = new TestDirectory();
        using var strict = UniFiProtectClient.CreateHandler(_configuration);
        using var optedIn = UniFiProtectClient.CreateHandler(_configuration with
        {
            SkipCertificateValidation = true,
            CertificateAuthorityFile = System.IO.Path.Combine(directory.Path, "does-not-exist.pem")
        });
        using var anotherStrict = UniFiProtectClient.CreateHandler(_configuration);
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=unifi.local", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var message = new HttpRequestMessage(HttpMethod.Get, "https://protect.test");

        // Act
        var accepted = optedIn.ServerCertificateCustomValidationCallback!(message, certificate, null,
            SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors);

        // Assert
        Assert.True(accepted);
        Assert.False(optedIn.AllowAutoRedirect);
        Assert.Null(strict.ServerCertificateCustomValidationCallback);
        Assert.Null(anotherStrict.ServerCertificateCustomValidationCallback);
    }

    /// <summary>Verifies camera minors survive major-channel changes, ordering, removals, additions and store restarts.</summary>
    [Fact]
    public async Task Numbering_PersistsIdentity_WithoutReusingRemovedNumbers()
    {
        // Arrange
        using var directory = new TestDirectory();
        var id = PhysicalDeviceId.New();
        var numbers = new ProtectChannelNumbers(directory.Path);

        // Act
        var first = await numbers.AssignAsync(id, ["b", "a"], 1000, TestContext.Current.CancellationToken);
        var reloaded = await new ProtectChannelNumbers(directory.Path).AssignAsync(id, ["c", "b"], 2000, TestContext.Current.CancellationToken);
        var restored = await numbers.AssignAsync(id, ["a", "c"], 3000, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("1000.1", first["a"]);
        Assert.Equal("1000.2", first["b"]);
        Assert.Equal("2000.2", reloaded["b"]);
        Assert.Equal("2000.3", reloaded["c"]);
        Assert.Equal("3000.1", restored["a"]);
        Assert.Equal("3000.3", restored["c"]);
    }

    /// <summary>Verifies integer-only assignments migrate once in numeric order, even without newly discovered cameras.</summary>
    [Fact]
    public async Task Numbering_LegacyState_MigratesAndRetainsRemovedCameras()
    {
        // Arrange
        using var directory = new TestDirectory();
        var id = PhysicalDeviceId.New();
        var path = System.IO.Path.Combine(directory.Path, $"{id.Value:N}.json");
        await File.WriteAllTextAsync(path, """{"a":1200,"removed":1001,"z":1000}""", TestContext.Current.CancellationToken);

        // Act
        var migrated = await new ProtectChannelNumbers(directory.Path).AssignAsync(id, ["a", "z"], 1000, TestContext.Current.CancellationToken);
        var persisted = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).GetProperty("cameraNumbers");
        var next = await new ProtectChannelNumbers(directory.Path).AssignAsync(id, ["a", "z", "new"], 2000, TestContext.Current.CancellationToken);
        var returned = await new ProtectChannelNumbers(directory.Path).AssignAsync(id, ["removed"], 3000, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("1000.1", migrated["z"]);
        Assert.Equal("1000.3", migrated["a"]);
        Assert.Equal(2, persisted.GetProperty("removed").GetInt32());
        Assert.Equal("2000.1", next["z"]);
        Assert.Equal("2000.3", next["a"]);
        Assert.Equal("2000.4", next["new"]);
        Assert.Equal("3000.2", returned["removed"]);
    }

    /// <summary>Verifies corrupt persisted numbering cannot silently renumber existing channels.</summary>
    [Theory]
    [InlineData("""{"a":1000,"b":1000}""")]
    [InlineData("""{"a":1000,"a":1001}""")]
    [InlineData("""{"cameraNumbers":{"a":1,"b":1}}""")]
    [InlineData("""{"cameraNumbers":{"a":1,"a":2}}""")]
    [InlineData("""{"cameraNumbers":null}""")]
    [InlineData("""{"cameraNumbers":{"a":1},"b":1001}""")]
    [InlineData("null")]
    public async Task Numbering_CorruptState_FailsWithoutOverwriting(string json)
    {
        // Arrange
        using var directory = new TestDirectory();
        var id = PhysicalDeviceId.New();
        var path = System.IO.Path.Combine(directory.Path, $"{id.Value:N}.json");
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        // Act
        var exception = await Record.ExceptionAsync(() => new ProtectChannelNumbers(directory.Path).AssignAsync(id, ["c"], 1000, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidDataException>(exception);
        Assert.Equal(json, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    /// <summary>Verifies wired status requires positive wired evidence and Wi-Fi uses documented dBm normalization.</summary>
    [Theory]
    [InlineData("""{"wiredConnectionState":{"phyRate":1000}}""", 100)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":-75}}""", 50)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":-100}}""", 0)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":-120}}""", 0)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":-40}}""", 100)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":null}}""", null)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":"-75"}}""", null)]
    [InlineData("""{"wiredConnectionState":{"phyRate":null}}""", null)]
    [InlineData("""{"isConnected":false,"wiredConnectionState":{"phyRate":1000}}""", null)]
    [InlineData("""{"wifiConnectionState":{"signalStrength":75}}""", null)]
    [InlineData("""{"wiredConnectionState":{"phyRate":1000},"wifiConnectionState":{"signalStrength":-60}}""", null)]
    [InlineData("{}", null)]
    public void Telemetry_DistinguishesUnknownFromZero(string json, int? expected)
    {
        // Arrange
        var camera = JsonSerializer.Deserialize<JsonElement>(json);

        // Act
        var result = ProtectConnection.Parse(camera);

        // Assert
        Assert.Equal(expected, result.Strength);
        Assert.Equal(expected is null, result.Error is not null);
    }

    /// <summary>Verifies optional private sessions use no integration key and renew once on rejection.</summary>
    [Fact]
    public async Task Telemetry_RenewsPrivateSession_WithoutSendingApiKey()
    {
        // Arrange
        var logins = 0;
        var queries = 0;
        using var handler = new Handler(request =>
        {
            Assert.False(request.Headers.Contains("X-API-KEY"));
            if (request.RequestUri!.AbsolutePath == "/api/auth/login")
            {
                logins++;
                Assert.Equal(HttpMethod.Post, request.Method);
                return Json("{}");
            }
            queries++;
            return queries == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json("""[{"id":"a","wiredConnectionState":{"phyRate":100}}]""");
        });
        using var client = new UniFiProtectClient(_configuration with { TelemetryUsername = "local-user", TelemetryPassword = "secret" }, handler);

        // Act
        var connections = await client.GetConnectionsAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, logins);
        Assert.Equal(2, queries);
        Assert.Equal(100, connections["a"].Strength);
    }

    /// <summary>Verifies real telemetry cookies never authorize public requests, and public cookies cannot replace the private session.</summary>
    [Fact]
    public async Task Telemetry_Cookies_AreIsolatedFromIntegrationRequests()
    {
        // Arrange
        using var listener = LoopbackHttpListener.Start(out var port);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var observed = new List<(string Path, string? Cookie, string? ApiKey)>();
        var server = ServeAsync();
        using var client = new UniFiProtectClient(_configuration with
        {
            BaseUrl = $"http://127.0.0.1:{port}/",
            TelemetryUsername = "test-local-user",
            TelemetryPassword = "test-password"
        });
        try
        {
            // Act
            await client.GetVersionAsync(lifetime.Token);
            var first = await client.GetConnectionsAsync(lifetime.Token);
            var cameras = await client.GetCamerasAsync(lifetime.Token);
            await client.GetConsoleNameAsync(lifetime.Token);
            var stream = await client.GetStreamAsync("a", lifetime.Token);
            var second = await client.GetConnectionsAsync(lifetime.Token);
            await server;

            // Assert
            Assert.Equal(100, first["a"].Strength);
            Assert.Equal(100, second["a"].Strength);
            Assert.Single(cameras);
            Assert.Equal("rtsps", stream.Scheme);
            var integration = observed.Where(request => request.Path.StartsWith("/proxy/protect/integration/", StringComparison.Ordinal)).ToArray();
            Assert.Equal(4, integration.Length);
            Assert.All(integration, request =>
            {
                Assert.Null(request.Cookie);
                Assert.Equal("private-api-key", request.ApiKey);
            });
            var telemetry = observed.Where(request => request.Path == "/proxy/protect/api/cameras").ToArray();
            Assert.Equal(2, telemetry.Length);
            Assert.All(telemetry, request => Assert.Equal("TOKEN=private-session", request.Cookie));
            Assert.All(observed.Where(request => !request.Path.StartsWith("/proxy/protect/integration/", StringComparison.Ordinal)), request => Assert.Null(request.ApiKey));
            Assert.Single(observed, request => request.Path == "/api/auth/login");
        }
        finally
        {
            await lifetime.CancelAsync();
            listener.Stop();
            await Record.ExceptionAsync(() => server);
        }

        async Task ServeAsync()
        {
            for (var index = 0; index < 7; index++)
            {
                var context = await listener.GetContextAsync().WaitAsync(lifetime.Token);
                try
                {
                    await context.Request.InputStream.CopyToAsync(Stream.Null, lifetime.Token);
                    var path = context.Request.Url!.AbsolutePath;
                    var cookie = context.Request.Headers["Cookie"];
                    observed.Add((path, cookie, context.Request.Headers["X-API-KEY"]));
                    var integration = path.StartsWith("/proxy/protect/integration/", StringComparison.Ordinal);
                    var login = path == "/api/auth/login";
                    var rejected = integration ? cookie is not null : !login && cookie != "TOKEN=private-session";
                    context.Response.StatusCode = rejected ? 401 : 200;
                    if (integration || login)
                    {
                        context.Response.Headers.Add("Set-Cookie", $"TOKEN={(login ? "private-session" : "integration-session")}; Path=/; HttpOnly");
                    }
                    var payload = Encoding.UTF8.GetBytes(path switch
                    {
                        "/api/auth/login" => "{}",
                        "/proxy/protect/integration/v1/meta/info" => """{"applicationVersion":"7.1.87"}""",
                        "/proxy/protect/integration/v1/nvrs" => """{"name":"Test console"}""",
                        "/proxy/protect/integration/v1/cameras/a/rtsps-stream" => """{"high":"rtsps://127.0.0.1/test-stream"}""",
                        _ => """[{"id":"a","name":"Front","state":"CONNECTED","wiredConnectionState":{"phyRate":100}}]"""
                    });
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = payload.Length;
                    await context.Response.OutputStream.WriteAsync(payload, lifetime.Token);
                }
                finally
                {
                    context.Response.Close();
                }
            }
        }
    }

    /// <summary>Verifies portable settings never expose persisted secrets and preserve unedited values.</summary>
    [Fact]
    public void Settings_PreserveSecrets_AndRejectInvalidConfiguration()
    {
        // Arrange
        using var directory = new TestDirectory();
        var driver = new UniFiProtectDriver(directory.Path, new RejectMedia());
        var configuration = new AdapterConfiguration(driver.Kind, JsonSerializer.SerializeToElement(_configuration));

        // Act
        var snapshot = driver.GetSettings(configuration);
        var result = driver.ApplySettings(configuration,
        [
            new() { Key = "quality", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement("low") },
            new() { Key = "startingChannelNumber", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(2000) }
        ]);
        var invalid = driver.ApplySettings(configuration, [new() { Key = "maximumStreams", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(0) }]);

        // Assert
        Assert.DoesNotContain("private-api-key", JsonSerializer.Serialize(snapshot), StringComparison.Ordinal);
        Assert.True(result.Succeeded);
        Assert.Equal("private-api-key", UniFiProtectConfiguration.Read(result.Configuration!.Configuration).ApiKey);
        Assert.Equal("low", UniFiProtectConfiguration.Read(result.Configuration.Configuration).Quality);
        Assert.Equal(2000, UniFiProtectConfiguration.Read(result.Configuration.Configuration).StartingChannelNumber);
        Assert.False(invalid.Succeeded);
    }

    /// <summary>Verifies existing settings remain strict and portable boolean edits can explicitly enable or disable validation bypass.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Settings_CertificateValidationOptIn_RoundTrips(bool skipCertificateValidation)
    {
        // Arrange
        using var directory = new TestDirectory();
        var driver = new UniFiProtectDriver(directory.Path, new RejectMedia());
        var existing = new AdapterConfiguration(driver.Kind, JsonSerializer.SerializeToElement(new { baseUrl = "https://protect.test", apiKey = "private-api-key" }));
        Assert.False(UniFiProtectConfiguration.Read(existing.Configuration).SkipCertificateValidation);
        var initial = driver.ApplySettings(existing,
            [new() { Key = "skipCertificateValidation", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(!skipCertificateValidation) }]);

        // Act
        var result = driver.ApplySettings(initial.Configuration!,
            [new() { Key = "skipCertificateValidation", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.SerializeToElement(skipCertificateValidation) }]);
        var snapshot = driver.GetSettings(result.Configuration!);

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(skipCertificateValidation, UniFiProtectConfiguration.Read(result.Configuration!.Configuration).SkipCertificateValidation);
        Assert.Equal(skipCertificateValidation, snapshot.Values.Single(value => value.Key == "skipCertificateValidation").Value!.Value.GetBoolean());
        Assert.Equal("private-api-key", UniFiProtectConfiguration.Read(result.Configuration.Configuration).ApiKey);
    }

    /// <summary>Verifies truthy strings, numbers, null and clearing cannot accidentally enable a security-sensitive boolean.</summary>
    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("null")]
    public void Settings_CertificateValidationOptIn_RejectsNonBooleanEdits(string json)
    {
        // Arrange
        using var directory = new TestDirectory();
        var driver = new UniFiProtectDriver(directory.Path, new RejectMedia());
        var configuration = new AdapterConfiguration(driver.Kind, JsonSerializer.SerializeToElement(_configuration));

        // Act
        var result = driver.ApplySettings(configuration,
            [new() { Key = "skipCertificateValidation", Action = AdapterSettingEditAction.Set, Value = JsonSerializer.Deserialize<JsonElement>(json) }]);
        var clear = driver.ApplySettings(configuration, [new() { Key = "skipCertificateValidation", Action = AdapterSettingEditAction.Clear }]);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Contains("skipCertificateValidation", result.Errors.Keys);
        Assert.False(clear.Succeeded);
    }

    /// <summary>Verifies incomplete adapter envelopes report validation errors rather than throwing.</summary>
    [Fact]
    public void Settings_UndefinedConfiguration_ReportsValidationError()
    {
        // Arrange
        using var directory = new TestDirectory();
        var driver = new UniFiProtectDriver(directory.Path, new RejectMedia());

        // Act
        var errors = driver.Validate(new AdapterConfiguration(driver.Kind, default));

        // Assert
        Assert.NotEmpty(errors);
    }

    /// <summary>Verifies repeated composition does not register duplicate physical adapter kinds.</summary>
    [Fact]
    public void Registration_IsIdempotent()
    {
        // Arrange
        using var directory = new TestDirectory();
        var services = new ServiceCollection().AddSingleton<IMediaProcessFactory>(new RejectMedia());

        // Act
        services.AddUniFiProtect(directory.Path).AddUniFiProtect(directory.Path);
        using var provider = services.BuildServiceProvider();
        var drivers = provider.GetServices<IPhysicalTunerDriver>().ToArray();

        // Assert
        Assert.Same(provider.GetRequiredService<UniFiProtectDriver>(), Assert.Single(drivers));
    }

    /// <summary>Verifies rejected API credentials produce a nonretryable setup error and release the reserved slot.</summary>
    [Fact]
    public async Task Device_RejectedKey_IsNotRetryable()
    {
        // Arrange
        using var directory = new TestDirectory();
        var rejected = false;
        using var client = new UniFiProtectClient(_configuration, new Handler(_ => rejected
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Json("""[{"id":"a","state":"CONNECTED"}]""")));
        using var device = new UniFiProtectDevice(PhysicalDeviceId.New(), "Cameras", _configuration, "7.1.87", client,
            new ProtectChannelNumbers(directory.Path), new NetworkStreamAcquisition(new RejectMedia()));
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken));
        rejected = true;

        // Act
        var exception = await Assert.ThrowsAsync<PhysicalStreamAcquisitionException>(async () =>
            await device.OpenStreamAsync(new() { ChannelId = channel.Id }, TestContext.Current.CancellationToken));
        rejected = false;
        var status = await device.RefreshStatusAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("protect_authorization_failed", exception.Code);
        Assert.False(exception.Retryable);
        Assert.Empty(status.Receivers);
    }

    /// <summary>Verifies connection probing stays read-only and offline cameras remain stable lineup entries.</summary>
    [Fact]
    public async Task Device_OfflineCameraRemainsInLineup_AndCannotAcquire()
    {
        // Arrange
        using var directory = new TestDirectory();
        var driver = new UniFiProtectDriver(new ProtectChannelNumbers(directory.Path), new NetworkStreamAcquisition(new RejectMedia()), configuration =>
            new UniFiProtectClient(configuration, new Handler(request => Json(request.RequestUri!.AbsolutePath.EndsWith("meta/info", StringComparison.Ordinal)
                ? """{"applicationVersion":"7.1.87"}""" : """[{"id":"a","name":"Front","state":"DISCONNECTED"}]"""))));
        var configuration = new AdapterConfiguration(driver.Kind, JsonSerializer.SerializeToElement(_configuration));
        var id = PhysicalDeviceId.New();
        var device = await driver.CreateAsync(id, "Cameras", configuration, TestContext.Current.CancellationToken);
        using var lifetime = (IDisposable)device;

        // Act
        var channels = await device.RefreshLineupAsync(TestContext.Current.CancellationToken);
        var exception = await Record.ExceptionAsync(async () => await device.OpenStreamAsync(new() { ChannelId = Assert.Single(channels).Id }, TestContext.Current.CancellationToken));
        var status = await ((IPhysicalDeviceStatusCapability)device).RefreshStatusAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("Front", Assert.Single(channels).ProviderName);
        Assert.Equal("1000.1", Assert.Single(channels).ProviderNumber);
        Assert.Equal(PhysicalStreamFailureCategory.NoSignal, Assert.IsType<PhysicalStreamAcquisitionException>(exception).Category);
        Assert.Empty(status.Receivers);
        Assert.Equal(4, device.Snapshot.Capacity.TunerCount);
        Assert.DoesNotContain("secret", ((IPhysicalStreamDiagnosticCapability)device).CreateDiagnosticUri("a").AbsoluteUri, StringComparison.Ordinal);
    }

    /// <summary>Verifies the console's explicit TLS policy reaches actual camera acquisitions in either direction.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Device_Acquisition_UsesConfiguredCertificateValidation(bool skipCertificateValidation)
    {
        // Arrange
        using var directory = new TestDirectory();
        var configuration = _configuration with { SkipCertificateValidation = skipCertificateValidation };
        var factory = new ProtectNetworkAcquisitionTests.CameraProcessFactory(ProtectNetworkAcquisitionTests.VideoPacket());
        using var client = new UniFiProtectClient(configuration, new Handler(request =>
            Json(request.RequestUri!.AbsolutePath.EndsWith("rtsps-stream", StringComparison.Ordinal)
                ? """{"high":"rtsps://protect.test/private-token"}""" : """[{"id":"a","state":"CONNECTED"}]""")));
        using var device = new UniFiProtectDevice(PhysicalDeviceId.New(), "Cameras", configuration, "7.1.87", client,
            new ProtectChannelNumbers(directory.Path), new NetworkStreamAcquisition(factory));
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken));

        // Act
        await using (var lease = await device.OpenStreamAsync(new() { ChannelId = channel.Id }, TestContext.Current.CancellationToken))
        {
            // Assert
            var arguments = factory.Request!.Arguments.ToArray();
            Assert.Contains("-tls_verify", arguments);
            Assert.Equal(skipCertificateValidation ? "0" : "1", arguments[Array.IndexOf(arguments, "-tls_verify") + 1]);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Verifies slots reflect acquired video, independent telemetry failures, loss of connectivity, finite admission, and release.</summary>
    [Theory]
    [InlineData("wired", 100, true)]
    [InlineData("wifi", 50, true)]
    [InlineData("telemetry-failure", null, true)]
    [InlineData("disconnected", null, false)]
    public async Task Device_StatusAndCapacity_FollowMediaAndConnectionEvidence(string mode, int? strength, bool streaming)
    {
        // Arrange
        using var directory = new TestDirectory();
        var offline = false;
        var urls = 0;
        var factory = new ProtectNetworkAcquisitionTests.CameraProcessFactory(ProtectNetworkAcquisitionTests.VideoPacket());
        var configuration = _configuration with { MaximumStreams = 1, TelemetryUsername = "local", TelemetryPassword = "secret" };
        using var client = new UniFiProtectClient(configuration, new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/auth/login")
            {
                return Json("{}");
            }
            if (path == "/proxy/protect/api/cameras")
            {
                return Json(mode == "telemetry-failure" ? "invalid" : mode == "wifi"
                    ? """[{"id":"a","wifiConnectionState":{"signalStrength":-75}}]"""
                    : """[{"id":"a","wiredConnectionState":{"phyRate":100}}]""");
            }
            if (path.EndsWith("rtsps-stream", StringComparison.Ordinal))
            {
                urls++;
                return Json($$"""{"high":"rtsps://protect.test/token-{{urls}}?enableSrtp"}""");
            }
            return Json(offline ? """[{"id":"a","name":"Front","state":"DISCONNECTED"}]""" : """[{"id":"a","name":"Front","state":"CONNECTED"}]""");
        }));
        using var device = new UniFiProtectDevice(PhysicalDeviceId.New(), "Cameras", configuration, "7.1.87", client,
            new ProtectChannelNumbers(directory.Path), new NetworkStreamAcquisition(factory));
        var channel = Assert.Single(await device.RefreshLineupAsync(TestContext.Current.CancellationToken));
        var request = new PhysicalStreamRequest { ChannelId = channel.Id };

        // Act
        await using (var lease = await device.OpenStreamAsync(request, TestContext.Current.CancellationToken))
        {
            offline = mode == "disconnected";
            var status = await device.RefreshStatusAsync(TestContext.Current.CancellationToken);
            var receiver = Assert.Single(status.Receivers);
            var capacityError = await Assert.ThrowsAsync<PhysicalStreamAcquisitionException>(async () => await device.OpenStreamAsync(request, TestContext.Current.CancellationToken));

            // Assert
            Assert.Equal(PhysicalStreamFailureCategory.Capacity, capacityError.Category);
            Assert.Equal(streaming, receiver.HasLock);
            Assert.Equal(streaming, receiver.IsStreaming);
            Assert.Equal(strength, receiver.SignalStrength);
            Assert.Equal(channel.Id, receiver.SourceChannelId);
            Assert.Equal("Front", receiver.ChannelName);
            Assert.Equal(0, receiver.Index);
            Assert.Equal(strength is null, receiver.SignalError is not null);
            Assert.Null(receiver.SignalQuality);
            Assert.Null(receiver.SymbolQuality);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Empty((await device.RefreshStatusAsync(TestContext.Current.CancellationToken)).Receivers);
        offline = false;
        await using (var reopened = await device.OpenStreamAsync(request, TestContext.Current.CancellationToken))
        {
            Assert.Equal(2, urls);
            Assert.Equal(0, Assert.Single((await device.RefreshStatusAsync(TestContext.Current.CancellationToken)).Receivers).Index);
        }
        await factory.Exited.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
    }

    private sealed class RejectMedia : IMediaProcessFactory
    {
        /// <inheritdoc />
        public System.Diagnostics.Process Start(MediaProcessRequest request) => throw new InvalidOperationException("No media process should be started in this test.");
    }

    /// <summary>Owns isolated Protect allocation state shared by protocol regression tests.</summary>
    internal sealed class TestDirectory : IDisposable
    {
        /// <summary>Gets the test-owned state directory.</summary>
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lineup-protect-{Guid.NewGuid():N}");
        /// <summary>Creates isolated state.</summary>
        public TestDirectory() => Directory.CreateDirectory(Path);
        /// <inheritdoc />
        public void Dispose() => Directory.Delete(Path, true);
    }
}
