using System.Text.Json;

namespace Lineup.Plugin.UniFiProtect;

/// <summary>Local Protect connection and physical acquisition settings.</summary>
public sealed record UniFiProtectConfiguration
{
    /// <summary>Gets the local console HTTPS root URL.</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Gets the local integration API key.</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>Gets the explicitly selected stream quality.</summary>
    public string Quality { get; init; } = "high";

    /// <summary>Gets the camera major channel number; the persisted setting name is retained for compatibility.</summary>
    public int StartingChannelNumber { get; init; } = 1000;

    /// <summary>Gets the operator-imposed simultaneous source acquisition limit.</summary>
    public int MaximumStreams { get; init; } = 4;

    /// <summary>Gets whether tuning may explicitly enable a missing RTSPS quality on the selected camera.</summary>
    public bool CreateRtspsStreamsIfMissing { get; init; }

    /// <summary>Gets whether authorized Live Views are included as composed channels.</summary>
    public bool EnableLiveViews { get; init; }

    /// <summary>Gets the separate major channel number for stable Live View minors.</summary>
    public int? LiveViewMajorChannelNumber { get; init; }

    /// <summary>Gets a PEM CA file used when verifying HTTPS and PEM-capable RTSPS clients; Schannel requires OS trust instead.</summary>
    public string? CertificateAuthorityFile { get; init; }

    /// <summary>Gets whether this console's HTTPS and RTSPS connections explicitly skip certificate and hostname verification.</summary>
    public bool SkipCertificateValidation { get; init; }

    /// <summary>Gets the optional dedicated local user for undocumented connection telemetry.</summary>
    public string? TelemetryUsername { get; init; }

    /// <summary>Gets the optional local telemetry user's password.</summary>
    public string? TelemetryPassword { get; init; }

    /// <summary>Gets shared case-insensitive configuration serialization.</summary>
    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>Reads either persisted PascalCase or portable camelCase configuration.</summary>
    public static UniFiProtectConfiguration Read(JsonElement configuration) =>
        configuration.ValueKind == JsonValueKind.Object
            ? configuration.Deserialize<UniFiProtectConfiguration>(JsonOptions)!
            : throw new JsonException("Protect configuration must be an object.");

    /// <summary>Validates local settings without making network requests.</summary>
    internal IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            errors.Add("Protect requires an absolute local console HTTPS root URL without credentials, path, query, or fragment.");
        }
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Any(char.IsControl))
        {
            errors.Add("A valid Protect integration API key is required.");
        }
        if (Quality is not ("high" or "medium" or "low"))
        {
            errors.Add("Protect quality must be high, medium, or low.");
        }
        if (StartingChannelNumber is < 1 or > 999999)
        {
            errors.Add("The camera major channel number must be between 1 and 999999.");
        }
        if (MaximumStreams is < 1 or > 255)
        {
            errors.Add("Protect stream capacity must be between 1 and 255.");
        }
        if (EnableLiveViews && (LiveViewMajorChannelNumber is null or < 1 or > 999999 || LiveViewMajorChannelNumber == StartingChannelNumber))
        {
            errors.Add("Live Views require a major channel number between 1 and 999999 that differs from the camera major.");
        }
        if (!SkipCertificateValidation && !string.IsNullOrWhiteSpace(CertificateAuthorityFile) && !Path.IsPathFullyQualified(CertificateAuthorityFile))
        {
            errors.Add("The certificate authority file must be an absolute local PEM file path.");
        }
        if (string.IsNullOrWhiteSpace(TelemetryUsername) != string.IsNullOrWhiteSpace(TelemetryPassword))
        {
            errors.Add("Private telemetry requires both a dedicated local username and password, or neither.");
        }
        return errors;
    }
}
