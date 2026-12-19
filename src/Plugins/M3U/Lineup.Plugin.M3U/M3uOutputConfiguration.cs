using System.Text.Json;

namespace Lineup.Plugin.M3U;

/// <summary>Settings for one standalone M3U playlist virtual output.</summary>
public sealed record M3uOutputConfiguration
{
    /// <summary>Gets the optional externally reachable Lineup root URL used for management-hosted playlist links.</summary>
    /// <remarks>Dedicated listeners derive their links from listener bindings and ignore this value.</remarks>
    public string? AdvertisedBaseUrl { get; init; }

    /// <summary>Gets the optional XMLTV guide URL advertised in the playlist header.</summary>
    public string? GuideUrl { get; init; }

    /// <summary>Gets shared case-insensitive configuration serialization.</summary>
    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>Reads either persisted PascalCase or portable camelCase configuration.</summary>
    /// <param name="configuration">The adapter JSON object.</param>
    /// <returns>The typed configuration.</returns>
    /// <exception cref="JsonException">The configuration is not a JSON object.</exception>
    public static M3uOutputConfiguration Read(JsonElement configuration) =>
        configuration.ValueKind == JsonValueKind.Object
            ? configuration.Deserialize<M3uOutputConfiguration>(JsonOptions)!
            : throw new JsonException("M3U output configuration must be an object.");

    /// <summary>Gets the advertised root URL with a trailing slash, when configured and valid.</summary>
    /// <returns>The absolute root URL, or <see langword="null"/>.</returns>
    public Uri? GetAdvertisedBaseUri() => TryCreateBaseUrl(AdvertisedBaseUrl, out var uri) ? uri : null;

    /// <summary>Gets the guide URL advertised in the playlist header, when configured and valid.</summary>
    /// <returns>The absolute guide URL, or <see langword="null"/>.</returns>
    public Uri? GetGuideUri() => TryCreateUrl(GuideUrl, out var uri) ? uri : null;

    /// <summary>Validates settings without making network requests.</summary>
    internal IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(AdvertisedBaseUrl) && !TryCreateBaseUrl(AdvertisedBaseUrl, out _))
        {
            errors.Add("The M3U output advertised base URL must be an absolute HTTP or HTTPS URL without user information, a query or a fragment.");
        }
        if (!string.IsNullOrWhiteSpace(GuideUrl) && !TryCreateUrl(GuideUrl, out _))
        {
            errors.Add("The M3U output guide URL must be an absolute HTTP or HTTPS URL without user information or a fragment.");
        }
        return errors;
    }

    private static bool TryCreateUrl(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }
        if (parsed.Scheme is not ("http" or "https") || parsed.Host.Length == 0 || parsed.UserInfo.Length != 0 || parsed.Fragment.Length != 0)
        {
            return false;
        }
        uri = parsed;
        return true;
    }

    private static bool TryCreateBaseUrl(string? value, out Uri uri)
    {
        uri = null!;
        if (!TryCreateUrl(value, out var parsed) || parsed.Query.Length != 0)
        {
            return false;
        }
        uri = parsed.AbsolutePath.EndsWith('/') ? parsed : new Uri(parsed.AbsoluteUri + "/");
        return true;
    }
}
