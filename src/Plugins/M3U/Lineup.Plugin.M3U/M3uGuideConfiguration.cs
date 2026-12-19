using System.Text.Json;

namespace Lineup.Plugin.M3U;

/// <summary>Settings for one XMLTV guide source attached to M3U playlist inputs.</summary>
public sealed record M3uGuideConfiguration
{
    /// <summary>Gets an optional explicit XMLTV URL; when empty, the guide URLs advertised by the subscribed playlists are used.</summary>
    /// <remarks>Treated as a secret because providers commonly embed credentials in guide addresses.</remarks>
    public string? GuideUrl { get; init; }

    /// <summary>Gets the optional HTTP user agent used for guide downloads.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Gets whether every XMLTV channel is imported instead of only channels whose identifiers match a subscribed playlist's <c>tvg-id</c> values.</summary>
    public bool ImportAllChannels { get; init; }

    /// <summary>Gets whether guide HTTPS connections explicitly skip certificate and host-name verification.</summary>
    public bool SkipCertificateValidation { get; init; }

    /// <summary>Gets shared case-insensitive configuration serialization.</summary>
    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>Reads either persisted PascalCase or portable camelCase configuration.</summary>
    /// <param name="configuration">The adapter JSON object.</param>
    /// <returns>The typed configuration.</returns>
    /// <exception cref="JsonException">The configuration is not a JSON object.</exception>
    public static M3uGuideConfiguration Read(JsonElement configuration) =>
        configuration.ValueKind == JsonValueKind.Object
            ? configuration.Deserialize<M3uGuideConfiguration>(JsonOptions)!
            : throw new JsonException("M3U guide configuration must be an object.");

    /// <summary>Validates settings without making network requests.</summary>
    internal IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(GuideUrl) && !IsValidUrl(GuideUrl))
        {
            errors.Add("The XMLTV guide URL must be an absolute HTTP or HTTPS URL without embedded user information or a fragment.");
        }
        if (UserAgent is not null && UserAgent.Any(char.IsControl))
        {
            errors.Add("The XMLTV user agent cannot contain control characters.");
        }
        return errors;
    }

    private static bool IsValidUrl(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
}

/// <summary>Guide information published by one M3U playlist input.</summary>
/// <param name="GuideUrl">The playlist's advertised XMLTV URL, when present.</param>
/// <param name="TvgIds">Every non-empty <c>tvg-id</c> in the playlist.</param>
internal sealed record M3uGuideContext(Uri? GuideUrl, IReadOnlySet<string> TvgIds);
