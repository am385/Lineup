using System.Text.Json;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Plugin.LineupLink.Protocol;

namespace Lineup.Plugin.LineupLink.Physical;

/// <summary>Creates physical tuner inputs backed by remote Lineup Link virtual devices.</summary>
public sealed class LineupLinkPhysicalTunerDriver : IPhysicalTunerDriver, IPhysicalDeviceProbe, IAdapterSettingsProvider
{
    private static readonly JsonSerializerOptions _serializerOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Gets the kind.</summary>
    public string Kind => LineupLinkProtocol.AdapterKind;

    /// <summary>Gets the display name.</summary>
    public string DisplayName => "Lineup Link";

    /// <summary>Gets the supports user creation.</summary>
    public bool SupportsUserCreation => true;

    /// <summary>Gets the capabilities.</summary>
    public DeviceCapabilities Capabilities { get; } = new()
    {
        HasFiniteCapacity = true,
        SupportsTunerStatus = true,
        SupportsTunerControl = false,
        SupportsHardwareTranscoding = false
    };

    /// <summary>Gets the settings descriptor localized for the current UI culture.</summary>
    public AdapterSettingsDescriptor SettingsDescriptor => new()
    {
        AdapterKind = LineupLinkProtocol.AdapterKind,
        Fields =
        [
            new AdapterSettingDescriptor
            {
                Key = "baseUrl",
                Label = PluginText.Get("PhysicalBaseUrl"),
                Description = PluginText.Get("PhysicalBaseUrlHelp"),
                Kind = AdapterSettingKind.Uri,
                IsRequired = true,
                CanClear = false
            },
            new AdapterSettingDescriptor
            {
                Key = "virtualDeviceId",
                Label = PluginText.Get("PhysicalVirtualDeviceId"),
                Description = PluginText.Get("PhysicalVirtualDeviceIdHelp"),
                Kind = AdapterSettingKind.Guid,
                IsRequired = true,
                CanClear = false
            },
            new AdapterSettingDescriptor
            {
                Key = "accessToken",
                Label = PluginText.Get("PhysicalAccessToken"),
                Description = PluginText.Get("PhysicalAccessTokenHelp"),
                Kind = AdapterSettingKind.Secret,
                IsRequired = true,
                CanClear = false
            },
            new AdapterSettingDescriptor
            {
                Key = "transportSecurity",
                Label = PluginText.Get("PhysicalTransportSecurity"),
                Description = PluginText.Get("PhysicalTransportSecurityHelp"),
                Kind = AdapterSettingKind.Choice,
                CanClear = false,
                Choices =
                [
                    new AdapterSettingChoice { Value = "Https", Label = "HTTPS" },
                    new AdapterSettingChoice { Value = "Http", Label = "HTTP" }
                ]
            },
            new AdapterSettingDescriptor
            {
                Key = "certificateSha256",
                Label = PluginText.Get("PhysicalCertificateSha256"),
                Description = PluginText.Get("PhysicalCertificateSha256Help"),
                Kind = AdapterSettingKind.CertificateFingerprint,
                VisibleWhen =
                [
                    new AdapterSettingCondition { FieldKey = "transportSecurity", Value = "Https" }
                ]
            }
        ]
    };

    /// <summary>Creates default configuration.</summary>
    /// <param name="deviceId">Identity of the target device.</param>
    /// <returns>The operation's result.</returns>
    public AdapterConfiguration CreateDefaultConfiguration(PhysicalDeviceId deviceId) =>
        new(Kind, JsonSerializer.SerializeToElement(new LineupLinkPhysicalConfiguration()));

    /// <summary>Gets settings.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <returns>The operation's result.</returns>
    public AdapterSettingsSnapshot GetSettings(AdapterConfiguration configuration)
    {
        var typed = configuration.Configuration.Deserialize<LineupLinkPhysicalConfiguration>(_serializerOptions)
            ?? new LineupLinkPhysicalConfiguration();
        return new AdapterSettingsSnapshot
        {
            AdapterKind = Kind,
            Values =
            [
                Snapshot("baseUrl", typed.BaseUrl),
                Snapshot("virtualDeviceId", typed.VirtualDeviceId),
                new AdapterSettingSnapshot { Key = "accessToken", HasValue = !string.IsNullOrWhiteSpace(typed.AccessToken) },
                Snapshot("transportSecurity", typed.TransportSecurity.ToString()),
                Snapshot("certificateSha256", typed.CertificateSha256)
            ]
        };
    }

    /// <summary>Applies settings.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <param name="edits">The edits value.</param>
    /// <returns>The operation's result.</returns>
    public AdapterSettingsApplyResult ApplySettings(AdapterConfiguration configuration, IReadOnlyList<AdapterSettingEdit> edits)
    {
        var current = configuration.Configuration.Deserialize<LineupLinkPhysicalConfiguration>(_serializerOptions)
            ?? new LineupLinkPhysicalConfiguration();
        var baseUrl = current.BaseUrl;
        var virtualDeviceId = current.VirtualDeviceId;
        var accessToken = current.AccessToken;
        var transportSecurity = current.TransportSecurity;
        var certificateSha256 = current.CertificateSha256;
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            if (edit.Action == AdapterSettingEditAction.Preserve)
            {
                continue;
            }
            switch (edit.Key)
            {
                case "baseUrl":
                    if (!TryReadRequiredString(edit, ref baseUrl))
                    {
                        errors[edit.Key] = ["Remote base URL is required."];
                    }
                    break;
                case "virtualDeviceId":
                    if (edit.Action != AdapterSettingEditAction.Set ||
                        edit.Value is not JsonElement guidValue ||
                        guidValue.ValueKind != JsonValueKind.String ||
                        !Guid.TryParse(guidValue.GetString(), out virtualDeviceId))
                    {
                        errors[edit.Key] = ["A valid virtual-device GUID is required."];
                    }
                    break;
                case "accessToken":
                    if (!TryReadRequiredString(edit, ref accessToken))
                    {
                        errors[edit.Key] = ["Access token is required."];
                    }
                    break;
                case "transportSecurity":
                    if (edit.Action != AdapterSettingEditAction.Set ||
                        edit.Value is not JsonElement securityValue ||
                        securityValue.ValueKind != JsonValueKind.String ||
                        !Enum.TryParse(securityValue.GetString(), true, out transportSecurity))
                    {
                        errors[edit.Key] = ["Transport security must be HTTP or HTTPS."];
                    }
                    break;
                case "certificateSha256":
                    if (!TryReadOptionalString(edit, ref certificateSha256))
                    {
                        errors[edit.Key] = ["Certificate fingerprint must be text or cleared."];
                    }
                    break;
                default:
                    errors[edit.Key] = ["Unknown setting."];
                    break;
            }
        }
        if (errors.Count > 0)
        {
            return new AdapterSettingsApplyResult { Errors = errors };
        }

        var updated = new AdapterConfiguration(Kind, JsonSerializer.SerializeToElement(new LineupLinkPhysicalConfiguration
        {
            BaseUrl = baseUrl,
            VirtualDeviceId = virtualDeviceId,
            AccessToken = accessToken,
            TransportSecurity = transportSecurity,
            CertificateSha256 = certificateSha256
        }));
        var validation = Validate(updated);
        return validation.Count == 0
            ? new AdapterSettingsApplyResult { Configuration = updated }
            : new AdapterSettingsApplyResult
            {
                Errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [""] = validation }
            };
    }

    /// <summary>Validates the Lineup Link physical tuner driver.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <returns>The operation's result.</returns>
    public IReadOnlyList<string> Validate(AdapterConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var errors = new List<string>();
        if (!string.Equals(configuration.Kind, Kind, StringComparison.Ordinal))
        {
            errors.Add($"Adapter kind must be '{Kind}'.");
        }

        LineupLinkPhysicalConfiguration? typed = null;
        try
        {
            typed = configuration.Configuration.Deserialize<LineupLinkPhysicalConfiguration>(_serializerOptions);
        }
        catch (JsonException)
        {
            errors.Add("Lineup Link physical configuration must be a JSON object.");
        }

        if (typed is null)
        {
            if (errors.Count == 0)
            {
                errors.Add("Lineup Link physical configuration must be a JSON object.");
            }
            return errors;
        }
        if (!LineupLinkConfigurationValidation.TryNormalizeBaseUri(typed.BaseUrl, typed.TransportSecurity, out _))
        {
            errors.Add("Remote base URL must be an absolute HTTP or HTTPS root URL matching the selected transport security.");
        }
        if (typed.VirtualDeviceId == Guid.Empty)
        {
            errors.Add("Remote virtual-device ID is required.");
        }
        if (string.IsNullOrWhiteSpace(typed.AccessToken))
        {
            errors.Add("Access token is required.");
        }
        if (!LineupLinkConfigurationValidation.IsValidCertificateSha256(typed.CertificateSha256))
        {
            errors.Add("Certificate fingerprint must contain 64 hexadecimal SHA-256 characters.");
        }
        if (typed.TransportSecurity == LineupLinkTransportSecurity.Http && !string.IsNullOrWhiteSpace(typed.CertificateSha256))
        {
            errors.Add("Certificate pinning is available only for HTTPS connections.");
        }
        return errors;
    }

    /// <summary>Creates the Lineup Link physical tuner driver asynchronously.</summary>
    /// <param name="deviceId">Identity of the target device.</param>
    /// <param name="name">Name used by the operation.</param>
    /// <param name="configuration">Configuration to apply.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<IPhysicalTunerDevice> CreateAsync(PhysicalDeviceId deviceId, string name, AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var errors = Validate(configuration);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(configuration));
        }

        var typed = configuration.Configuration.Deserialize<LineupLinkPhysicalConfiguration>(_serializerOptions)!;
        var client = new LineupLinkClient(typed);
        try
        {
            var manifest = await client.GetManifestAsync(cancellationToken);
            if (manifest.TunerCount is < 0)
            {
                throw new InvalidDataException("The remote Lineup Link manifest reported a negative tuner capacity.");
            }
            return new LineupLinkPhysicalTunerDevice(deviceId, name, manifest, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Executes probe asynchronously.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<PhysicalDeviceProbeResult> ProbeAsync(AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var errors = Validate(configuration);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(configuration));
        }

        var typed = configuration.Configuration.Deserialize<LineupLinkPhysicalConfiguration>(_serializerOptions)!;
        using var client = new LineupLinkClient(typed);
        LineupLinkManifest manifest;
        try
        {
            manifest = await client.GetManifestAsync(cancellationToken);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new UnauthorizedAccessException("The remote Lineup Link device rejected the configured access token.", exception);
        }
        catch (HttpRequestException exception)
        {
            var status = exception.StatusCode is { } statusCode ? $" with HTTP {(int)statusCode}" : string.Empty;
            throw new HttpRequestException($"The remote Lineup Link device could not be reached{status}.", exception, exception.StatusCode);
        }
        if (manifest.TunerCount is < 0)
        {
            throw new InvalidDataException("The remote Lineup Link manifest reported a negative tuner capacity.");
        }

        return new PhysicalDeviceProbeResult
        {
            SuggestedName = manifest.Name,
            Details =
            [
                Detail("Probe_RemoteOutput", manifest.Name),
                Detail("Probe_InstanceId", manifest.InstanceId.ToString("D")),
                Detail("Probe_VirtualDeviceId", manifest.VirtualDeviceId.ToString("D")),
                Detail("Probe_Tuners", manifest.TunerCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? PluginText.Get("Probe_Unlimited")),
                Detail("Probe_ProtocolVersion", manifest.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Detail("Probe_GuideAvailable", PluginText.Get(manifest.GuideAvailable ? "Probe_Yes" : "Probe_No"))
            ]
        };
    }

    private static PhysicalDeviceProbeDetail Detail(string labelKey, string value) => new() { Label = PluginText.Get(labelKey), Value = value };

    private static AdapterSettingSnapshot Snapshot<T>(string key, T value) => new()
    {
        Key = key,
        Value = JsonSerializer.SerializeToElement(value),
        HasValue = value is not null
    };

    private static bool TryReadRequiredString(AdapterSettingEdit edit, ref string value)
    {
        if (edit.Action != AdapterSettingEditAction.Set ||
            edit.Value is not JsonElement element ||
            element.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(element.GetString()))
        {
            return false;
        }
        value = element.GetString()!.Trim();
        return true;
    }

    private static bool TryReadOptionalString(AdapterSettingEdit edit, ref string? value)
    {
        if (edit.Action == AdapterSettingEditAction.Clear)
        {
            value = null;
            return true;
        }
        if (edit.Action != AdapterSettingEditAction.Set ||
            edit.Value is not JsonElement element ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = string.IsNullOrWhiteSpace(element.GetString()) ? null : element.GetString()!.Trim();
        return true;
    }
}
