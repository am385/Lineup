using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Lineup.Plugin.UniFiProtect;

/// <summary>Bounded local official API calls and an isolated opt-in private telemetry session.</summary>
internal sealed class UniFiProtectClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _telemetryHttp;
    private readonly UniFiProtectConfiguration _configuration;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _integrationGate = new(1, 1);
    private DateTimeOffset _integrationRetryAt;
    private readonly SemaphoreSlim _telemetryGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _streamCreationGates = new(StringComparer.Ordinal);
    private bool _authenticated;

    /// <summary>Creates a console-scoped client; API keys are never sent to redirects or media URLs.</summary>
    internal UniFiProtectClient(UniFiProtectConfiguration configuration, HttpMessageHandler? handler = null, TimeProvider? timeProvider = null)
    {
        _configuration = configuration;
        _clock = timeProvider ?? TimeProvider.System;
        _http = CreateHttpClient(handler ?? CreateHandler(configuration));
        try
        {
            _telemetryHttp = CreateHttpClient(handler ?? CreateHandler(configuration, useCookies: true), disposeHandler: handler is null);
        }
        catch
        {
            _http.Dispose();
            throw;
        }
    }

    private HttpClient CreateHttpClient(HttpMessageHandler handler, bool disposeHandler = true) => new(handler, disposeHandler)
    {
        BaseAddress = new Uri(_configuration.BaseUrl),
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    /// <summary>Reads the application version without mutating camera configuration.</summary>
    internal async Task<string> GetVersionAsync(CancellationToken cancellationToken)
    {
        var value = await GetAsync("meta/info", cancellationToken);
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("applicationVersion", out var version) && version.ValueKind == JsonValueKind.String
            ? version.GetString()! : throw new InvalidDataException("Protect did not return an application version.");
    }

    /// <summary>Reads the console's configured name from the public NVR API, allowing an unset name.</summary>
    internal async Task<string?> GetConsoleNameAsync(CancellationToken cancellationToken)
    {
        var value = await GetAsync("nvrs", cancellationToken);
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("name", out var name) || name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            throw new InvalidDataException("Protect returned invalid NVR information.");
        }
        var consoleName = name.GetString();
        return string.IsNullOrWhiteSpace(consoleName) ? null : consoleName.Trim();
    }

    /// <summary>Reads the full camera inventory, including disconnected cameras.</summary>
    internal async Task<IReadOnlyList<ProtectCamera>> GetCamerasAsync(CancellationToken cancellationToken)
    {
        var value = await GetAsync("cameras", cancellationToken);
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Protect returned an invalid camera inventory.");
        }
        var cameras = value.EnumerateArray().Select(camera => new ProtectCamera(
            RequiredString(camera, "id"),
            camera.ValueKind == JsonValueKind.Object && camera.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "Camera",
            RequiredString(camera, "state"))).ToArray();
        if (cameras.Select(camera => camera.Id).Distinct(StringComparer.Ordinal).Count() != cameras.Length)
        {
            throw new InvalidDataException("Protect returned duplicate camera identities.");
        }
        return cameras;
    }

    /// <summary>Reads a fresh URL, creating only a missing selected quality when the operator explicitly enabled that policy; never deletes streams.</summary>
    internal async Task<Uri> GetStreamAsync(string cameraId, CancellationToken cancellationToken)
    {
        var gate = _streamCreationGates.GetOrAdd(cameraId, _ => new(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await GetOrCreateStreamAsync(cameraId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Uri> GetOrCreateStreamAsync(string cameraId, CancellationToken cancellationToken)
    {
        var path = $"cameras/{Uri.EscapeDataString(cameraId)}/rtsps-stream";
        var streams = await GetAsync(path, cancellationToken);
        if (streams.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Protect returned invalid RTSPS stream information.");
        }
        var knownQualities = new[] { "high", "medium", "low", "package" };
        if (!knownQualities.Any(quality => streams.TryGetProperty(quality, out _)) ||
            knownQualities.Any(quality => streams.TryGetProperty(quality, out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
        {
            throw new InvalidDataException("Protect returned invalid RTSPS quality information.");
        }
        if (!streams.TryGetProperty(_configuration.Quality, out var selected) || selected.ValueKind == JsonValueKind.Null)
        {
            if (!_configuration.CreateRtspsStreamsIfMissing)
            {
                throw new InvalidOperationException("The selected Protect stream quality is disabled. Enable it in Protect before streaming.");
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, $"proxy/protect/integration/v1/{path}")
            {
                Content = JsonContent.Create(new { qualities = new[] { _configuration.Quality } })
            };
            request.Headers.Add("X-API-KEY", _configuration.ApiKey);
            using var response = await SendIntegrationAsync(request, cancellationToken);
            EnsureSuccess(response, "Protect RTSPS creation");
            streams = await ReadJsonAsync(response, cancellationToken);
            if (streams.ValueKind != JsonValueKind.Object || !streams.TryGetProperty(_configuration.Quality, out selected))
            {
                throw new InvalidDataException("Protect did not return the requested RTSPS quality after creation.");
            }
        }
        if (selected.ValueKind != JsonValueKind.String || !Uri.TryCreate(selected.GetString(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "rtsps" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !string.Equals(uri.DnsSafeHost, _http.BaseAddress!.DnsSafeHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Protect returned an invalid or non-console RTSPS address.");
        }
        return uri;
    }

    /// <summary>Reads authorized Live Views without enabling streams or changing their definitions.</summary>
    internal async Task<IReadOnlyList<ProtectLiveView>> GetLiveViewsAsync(CancellationToken cancellationToken)
    {
        var value = await GetAsync("liveviews", cancellationToken);
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Protect returned an invalid Live View inventory.");
        }
        var views = value.EnumerateArray().Select(ProtectLiveView.Parse).ToArray();
        if (views.Select(view => view.Id).Distinct(StringComparer.Ordinal).Count() != views.Length)
        {
            throw new InvalidDataException("Protect returned duplicate Live View identities.");
        }
        return views;
    }

    /// <summary>Revalidates the selected Live View using the integration key immediately before a new tune.</summary>
    internal async Task<ProtectLiveView> GetLiveViewAsync(string id, CancellationToken cancellationToken) =>
        ProtectLiveView.Parse(await GetAsync($"liveviews/{Uri.EscapeDataString(id)}", cancellationToken));

    /// <summary>Reads optional private connection telemetry, renewing a rejected session once.</summary>
    internal async Task<IReadOnlyDictionary<string, ProtectConnection>> GetConnectionsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_configuration.TelemetryUsername))
        {
            return new Dictionary<string, ProtectConnection>(StringComparer.Ordinal);
        }
        await _telemetryGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!_authenticated)
                {
                    using var login = new HttpRequestMessage(HttpMethod.Post, "api/auth/login")
                    {
                        Content = JsonContent.Create(new { username = _configuration.TelemetryUsername, password = _configuration.TelemetryPassword, rememberMe = false })
                    };
                    using var response = await SendAsync(_telemetryHttp, login, cancellationToken);
                    EnsureSuccess(response, "Private telemetry login");
                    _authenticated = true;
                }
                using var request = new HttpRequestMessage(HttpMethod.Get, "proxy/protect/api/cameras");
                using var result = await SendAsync(_telemetryHttp, request, cancellationToken);
                if (result.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    _authenticated = false;
                    continue;
                }
                EnsureSuccess(result, "Private telemetry");
                var cameras = await ReadJsonAsync(result, cancellationToken);
                if (cameras.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException("Protect private telemetry returned an invalid camera inventory.");
                }
                var connections = new Dictionary<string, ProtectConnection>(StringComparer.Ordinal);
                foreach (var camera in cameras.EnumerateArray())
                {
                    if (!connections.TryAdd(RequiredString(camera, "id"), ProtectConnection.Parse(camera)))
                    {
                        throw new InvalidDataException("Protect private telemetry returned duplicate camera identities.");
                    }
                }
                return connections;
            }
            throw new UnauthorizedAccessException("Protect private telemetry authentication failed.");
        }
        finally
        {
            _telemetryGate.Release();
        }
    }

    private async Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"proxy/protect/integration/v1/{path}");
            request.Headers.Add("X-API-KEY", _configuration.ApiKey);
            using var response = await SendIntegrationAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                continue;
            }
            EnsureSuccess(response, "Protect integration API");
            return await ReadJsonAsync(response, cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendIntegrationAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), _clock);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await _integrationGate.WaitAsync(operation.Token);
            try
            {
                var delay = _integrationRetryAt - _clock.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _clock, operation.Token);
                }
                var response = await SendAsync(_http, request, operation.Token);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retry = response.Headers.RetryAfter;
                    _integrationRetryAt = retry?.Date ?? _clock.GetUtcNow() + (retry?.Delta ?? TimeSpan.FromSeconds(1));
                    if (_integrationRetryAt <= _clock.GetUtcNow())
                    {
                        _integrationRetryAt = _clock.GetUtcNow() + TimeSpan.FromSeconds(1);
                    }
                }
                return response;
            }
            finally
            {
                _integrationGate.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The local Protect console request timed out while waiting for API admission or a rate-limit cooldown.");
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new HttpRequestException("The local Protect console could not be reached. Check the address, TLS trust, and network connection.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The local Protect console request timed out.");
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Protect returned malformed JSON.");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnauthorizedAccessException($"{operation} rejected the configured credentials or permissions (HTTP {(int)response.StatusCode}).");
        }
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException($"{operation} is rate limited (HTTP 429). Wait for the console's cooldown before retrying.", null, response.StatusCode);
            }
            throw new HttpRequestException($"{operation} failed (HTTP {(int)response.StatusCode}). Check console availability and API support.", null, response.StatusCode);
        }
    }

    private static string RequiredString(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
            ? field.GetString()! : throw new InvalidDataException("Protect returned incomplete camera information.");

    /// <summary>Creates a redirect-free HTTPS handler with a console-scoped certificate policy and cookies disabled unless explicitly requested for telemetry.</summary>
    internal static HttpClientHandler CreateHandler(UniFiProtectConfiguration configuration, bool useCookies = false)
    {
        return new ConsoleHttpHandler(configuration.CertificateAuthorityFile, configuration.SkipCertificateValidation, useCookies);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _telemetryHttp.Dispose();
        _http.Dispose();
    }

    private sealed class ConsoleHttpHandler : HttpClientHandler
    {
        private readonly X509Certificate2Collection _authorities = [];

        /// <summary>Retains normal certificate checks unless the operator explicitly opts out for this console.</summary>
        public ConsoleHttpHandler(string? certificateAuthorityFile, bool skipCertificateValidation, bool useCookies)
        {
            AllowAutoRedirect = false;
            UseCookies = useCookies;
            if (skipCertificateValidation)
            {
                ServerCertificateCustomValidationCallback = DangerousAcceptAnyServerCertificateValidator;
                return;
            }
            if (string.IsNullOrWhiteSpace(certificateAuthorityFile))
            {
                return;
            }
            try
            {
                _authorities.ImportFromPemFile(certificateAuthorityFile);
                if (_authorities.Count == 0)
                {
                    throw new InvalidDataException("The Protect CA file contains no certificates.");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                {
                    return false;
                }
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.CustomTrustStore.AddRange(_authorities);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
                return chain.Build(certificate);
            };
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                foreach (var authority in _authorities)
                {
                    authority.Dispose();
                }
                _authorities.Clear();
            }
        }
    }
}

/// <summary>Safe camera discovery information, without media credentials.</summary>
internal sealed record ProtectCamera(string Id, string Name, string State);

/// <summary>Conservative private telemetry projection; absent Wi-Fi data never establishes a wired link.</summary>
internal sealed record ProtectConnection(bool Wired, int? Strength, string? Error)
{
    /// <summary>Projects known connection fields, preserving unknown or ambiguous telemetry.</summary>
    internal static ProtectConnection Parse(JsonElement camera)
    {
        if (camera.ValueKind != JsonValueKind.Object)
        {
            return new(false, null, "Protect connection telemetry is invalid.");
        }
        var wifi = camera.TryGetProperty("wifiConnectionState", out var wireless) && wireless.ValueKind == JsonValueKind.Object;
        var wired = camera.TryGetProperty("wiredConnectionState", out var ethernet) && ethernet.ValueKind == JsonValueKind.Object &&
            ethernet.TryGetProperty("phyRate", out var rate) && rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out var speed) && double.IsFinite(speed) && speed > 0;
        if (camera.TryGetProperty("isConnected", out var connected) && connected.ValueKind == JsonValueKind.False)
        {
            return new(false, null, "Protect private telemetry reports a disconnected camera.");
        }
        if (wired && !wifi)
        {
            return new(true, 100, null);
        }
        if (wifi && !wired && wireless.TryGetProperty("signalStrength", out var signal) && signal.ValueKind == JsonValueKind.Number && signal.TryGetInt32(out var dbm) && dbm < 0)
        {
            // Same private dBm field used by Home Assistant; expose a documented -100..-50 dBm linear estimate.
            return new(false, (int)Math.Clamp(2L * (dbm + 100L), 0, 100), null);
        }
        return new(false, null, wifi ? "Protect Wi-Fi signal is missing, invalid, or ambiguous." : "Protect connection type is unavailable or ambiguous.");
    }
}
