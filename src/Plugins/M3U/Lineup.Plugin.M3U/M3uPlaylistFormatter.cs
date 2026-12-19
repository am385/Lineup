using System.Text;

namespace Lineup.Plugin.M3U;

/// <summary>Writes provider-neutral extended M3U playlists.</summary>
public static class M3uPlaylistFormatter
{
    /// <summary>Formats a playlist with a <c>#EXTM3U</c> header, optional guide URL, and one <c>#EXTINF</c> line per entry.</summary>
    /// <param name="playlist">The playlist to format.</param>
    /// <returns>The playlist text using LF line endings.</returns>
    public static string Format(M3uPlaylist playlist)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        var builder = new StringBuilder("#EXTM3U");
        if (playlist.GuideUrl is { } guideUrl)
        {
            var value = Attribute(guideUrl.AbsoluteUri);
            builder.Append(" url-tvg=\"").Append(value).Append("\" x-tvg-url=\"").Append(value).Append('"');
        }
        builder.Append('\n');
        foreach (var entry in playlist.Entries)
        {
            builder.Append("#EXTINF:-1");
            AppendAttribute(builder, "tvg-id", entry.TvgId);
            AppendAttribute(builder, "tvg-chno", entry.ChannelNumber);
            AppendAttribute(builder, "tvg-name", entry.TvgName);
            AppendAttribute(builder, "tvg-logo", entry.Logo);
            AppendAttribute(builder, "group-title", entry.Group);
            builder.Append(',').Append(SingleLine(entry.Name)).Append('\n');
            builder.Append(entry.StreamUrl.AbsoluteUri).Append('\n');
        }
        return builder.ToString();
    }

    private static void AppendAttribute(StringBuilder builder, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            builder.Append(' ').Append(name).Append("=\"").Append(Attribute(value)).Append('"');
        }
    }

    private static string Attribute(string value) => SingleLine(value).Replace('"', '\'');

    private static string SingleLine(string value) =>
        string.Join(' ', value.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
