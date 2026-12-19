using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Guides;

namespace Lineup.Plugin.M3U;

/// <summary>Builds the playlist served by an M3U virtual output, identically for management-hosted and dedicated listeners.</summary>
public static class M3uOutputPlaylistBuilder
{
    /// <summary>Gets the playlist path relative to the output base URI.</summary>
    public const string PlaylistPath = "playlist.m3u";

    /// <summary>Gets the stream path prefix relative to the output base URI.</summary>
    public const string StreamPathPrefix = "stream/";

    /// <summary>Gets the playlist media type.</summary>
    public const string PlaylistMediaType = "audio/x-mpegurl";

    /// <summary>Gets the stream media type.</summary>
    public const string StreamMediaType = "video/mp2t";

    /// <summary>Formats a virtual lineup as an extended M3U playlist whose stream links resolve against <paramref name="baseUri"/>.</summary>
    /// <param name="channels">Channels published by the virtual output.</param>
    /// <param name="baseUri">The output root, ending in a slash, that serves <c>stream/{channel}</c>.</param>
    /// <param name="guideUri">An optional XMLTV guide URL advertised in the playlist header.</param>
    /// <returns>The playlist text.</returns>
    public static string Build(IEnumerable<ResolvedVirtualChannel> channels, Uri baseUri, Uri? guideUri)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(baseUri);
        var entries = channels
            .DistinctBy(channel => channel.Number, StringComparer.OrdinalIgnoreCase)
            .OrderBy(channel => channel.Number, ChannelNumberComparer.Instance)
            .Select(channel => CreateEntry(channel, baseUri))
            .ToArray();
        return M3uPlaylistFormatter.Format(new M3uPlaylist { Entries = entries, GuideUrl = guideUri });
    }

    /// <summary>Gets the stream URI for one published channel.</summary>
    /// <param name="baseUri">The output root, ending in a slash.</param>
    /// <param name="channelNumber">The published channel number.</param>
    /// <returns>The absolute stream URI.</returns>
    public static Uri GetStreamUri(Uri baseUri, string channelNumber) => new(baseUri, StreamPathPrefix + Uri.EscapeDataString(channelNumber));

    private static M3uEntry CreateEntry(ResolvedVirtualChannel channel, Uri baseUri) => new()
    {
        Name = string.IsNullOrWhiteSpace(channel.Name) ? channel.Number : channel.Name,
        StreamUrl = GetStreamUri(baseUri, channel.Number),
        // Matches the channel identifiers published by Lineup's XMLTV guide outputs so clients link guide data automatically.
        TvgId = $"lineup.channel.{Uri.EscapeDataString(channel.Number)}",
        TvgName = channel.Name,
        ChannelNumber = channel.Number,
        Logo = GetLogo(channel.Metadata),
        Group = channel.Metadata.GetValueOrDefault("group")
    };

    private static string? GetLogo(IReadOnlyDictionary<string, string> metadata)
    {
        if (!metadata.TryGetValue("logo", out var value) || !Uri.TryCreate(value, UriKind.Absolute, out var logo))
        {
            return null;
        }
        // The playlist is unauthenticated, so provider logo URLs that could carry credentials or tokens are not republished.
        var isWebUrl = logo.Scheme is "http" or "https";
        var mayCarryCredentials = logo.UserInfo.Length > 0 || logo.Query.Length > 0;
        return isWebUrl && !mayCarryCredentials ? logo.GetLeftPart(UriPartial.Path) : null;
    }
}
