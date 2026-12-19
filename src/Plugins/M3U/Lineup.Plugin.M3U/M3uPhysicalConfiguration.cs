using System.Text.Json;

namespace Lineup.Plugin.M3U;

/// <summary>Settings for one M3U playlist physical input.</summary>
public sealed record M3uPhysicalConfiguration
{
    /// <summary>Playlist-supplied channel numbers are used, with sequential numbers for missing or duplicate values.</summary>
    public const string PlaylistNumbering = "playlist";

    /// <summary>Every channel is numbered sequentially in playlist order.</summary>
    public const string SequentialNumbering = "sequential";

    /// <summary>Gets the HTTP(S) playlist URL, treated as a secret because providers commonly embed credentials in it.</summary>
    public string PlaylistUrl { get; init; } = string.Empty;

    /// <summary>Gets the optional HTTP user agent used for the playlist and its streams.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Gets the operator-imposed simultaneous stream limit.</summary>
    public int MaximumStreams { get; init; } = 2;

    /// <summary>Gets the channel-numbering strategy.</summary>
    public string ChannelNumbering { get; init; } = PlaylistNumbering;

    /// <summary>Gets the first sequentially assigned channel number.</summary>
    public int StartingChannelNumber { get; init; } = 1;

    /// <summary>Gets whether this source's HTTPS and RTSPS connections explicitly skip certificate and host-name verification.</summary>
    public bool SkipCertificateValidation { get; init; }

    /// <summary>Gets shared case-insensitive configuration serialization.</summary>
    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>Reads either persisted PascalCase or portable camelCase configuration.</summary>
    /// <param name="configuration">The adapter JSON object.</param>
    /// <returns>The typed configuration.</returns>
    /// <exception cref="JsonException">The configuration is not a JSON object.</exception>
    public static M3uPhysicalConfiguration Read(JsonElement configuration) =>
        configuration.ValueKind == JsonValueKind.Object
            ? configuration.Deserialize<M3uPhysicalConfiguration>(JsonOptions)!
            : throw new JsonException("M3U configuration must be an object.");

    /// <summary>Validates settings without making network requests.</summary>
    internal IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(PlaylistUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            errors.Add("The M3U playlist requires an absolute HTTP or HTTPS URL without embedded user information or a fragment.");
        }
        if (UserAgent is not null && UserAgent.Any(char.IsControl))
        {
            errors.Add("The M3U user agent cannot contain control characters.");
        }
        if (MaximumStreams is < 1 or > 255)
        {
            errors.Add("The M3U stream limit must be between 1 and 255.");
        }
        if (ChannelNumbering is not (PlaylistNumbering or SequentialNumbering))
        {
            errors.Add("M3U channel numbering must be playlist or sequential.");
        }
        if (StartingChannelNumber is < 1 or > 999999)
        {
            errors.Add("The first M3U channel number must be between 1 and 999999.");
        }
        return errors;
    }
}
