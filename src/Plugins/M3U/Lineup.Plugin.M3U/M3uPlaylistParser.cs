using System.Text;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Plugin.M3U;

/// <summary>Parses extended M3U playlists into bounded, validated channel entries.</summary>
public static class M3uPlaylistParser
{
    /// <summary>Maximum accepted playlist size in bytes.</summary>
    public const int MaximumBytes = 32 * 1024 * 1024;

    /// <summary>Maximum accepted number of playlist entries, including skipped entries.</summary>
    public const int MaximumEntries = 50_000;

    /// <summary>Maximum accepted length of one playlist line.</summary>
    public const int MaximumLineLength = 16 * 1024;

    private const string ExtInf = "#EXTINF:";
    private const string ExtGrp = "#EXTGRP:";
    private const string ExtVlcOpt = "#EXTVLCOPT:";

    /// <summary>Reads and parses a bounded UTF-8 playlist stream.</summary>
    /// <param name="content">The playlist content.</param>
    /// <param name="baseUri">Optional playlist location used to resolve relative stream URLs.</param>
    /// <param name="cancellationToken">Token used to cancel reading.</param>
    /// <param name="allowedSchemes">Accepted stream URL schemes; defaults to the network acquisition schemes.</param>
    /// <returns>The parsed playlist.</returns>
    /// <exception cref="InvalidDataException">The content exceeds a limit or is not an extended M3U playlist.</exception>
    public static async Task<M3uPlaylist> ParseAsync(Stream content, Uri? baseUri, CancellationToken cancellationToken, IReadOnlyCollection<string>? allowedSchemes = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaximumBytes)
            {
                throw new InvalidDataException($"The playlist exceeds the {MaximumBytes / (1024 * 1024)} MiB limit.");
            }
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
        {
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        }
        return Parse(Encoding.UTF8.GetString(bytes), baseUri, allowedSchemes);
    }

    /// <summary>Parses playlist text.</summary>
    /// <param name="content">The playlist text.</param>
    /// <param name="baseUri">Optional playlist location used to resolve relative stream URLs.</param>
    /// <param name="allowedSchemes">Accepted stream URL schemes; defaults to the network acquisition schemes.</param>
    /// <returns>The parsed playlist.</returns>
    /// <exception cref="InvalidDataException">The content exceeds a limit or is not an extended M3U playlist.</exception>
    public static M3uPlaylist Parse(string content, Uri? baseUri = null, IReadOnlyCollection<string>? allowedSchemes = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var schemes = new HashSet<string>(allowedSchemes ?? NetworkStreamAcquisition.SupportedSchemes, StringComparer.OrdinalIgnoreCase);
        var entries = new List<M3uEntry>();
        var skipped = 0;
        Uri? guideUrl = null;
        var headerSeen = false;
        PendingEntry? pending = null;
        foreach (var rawLine in content.TrimStart('\uFEFF').Split('\n'))
        {
            if (rawLine.Length > MaximumLineLength)
            {
                throw new InvalidDataException($"A playlist line exceeds the {MaximumLineLength}-character limit.");
            }
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            if (!headerSeen)
            {
                if (!line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The content is not an extended M3U playlist; it must start with #EXTM3U.");
                }
                headerSeen = true;
                guideUrl = ReadGuideUrl(ParseAttributes(line.AsSpan("#EXTM3U".Length), out _));
                continue;
            }
            if (line.StartsWith(ExtInf, StringComparison.OrdinalIgnoreCase))
            {
                pending = ParseExtInf(line.AsSpan(ExtInf.Length), pending);
            }
            else if (line.StartsWith(ExtGrp, StringComparison.OrdinalIgnoreCase))
            {
                pending ??= new PendingEntry();
                pending.Group ??= NullIfEmpty(line[ExtGrp.Length..]);
            }
            else if (line.StartsWith(ExtVlcOpt, StringComparison.OrdinalIgnoreCase))
            {
                pending ??= new PendingEntry();
                AddOption(pending.Options, line[ExtVlcOpt.Length..]);
            }
            else if (line[0] != '#')
            {
                if (entries.Count + skipped >= MaximumEntries)
                {
                    throw new InvalidDataException($"The playlist exceeds the {MaximumEntries}-entry limit.");
                }
                var entry = CreateEntry(line, baseUri, schemes, pending ?? new PendingEntry(), entries.Count + skipped + 1);
                if (entry is null)
                {
                    skipped++;
                }
                else
                {
                    entries.Add(entry);
                }
                pending = null;
            }
        }
        if (!headerSeen)
        {
            throw new InvalidDataException("The content is not an extended M3U playlist; it must start with #EXTM3U.");
        }
        return new M3uPlaylist { Entries = entries, GuideUrl = guideUrl, SkippedEntries = skipped };
    }

    private static PendingEntry ParseExtInf(ReadOnlySpan<char> payload, PendingEntry? previous)
    {
        var index = 0;
        while (index < payload.Length && payload[index] is not (' ' or '\t' or ','))
        {
            index++;
        }
        var attributes = ParseAttributes(payload[index..], out var title);
        var entry = new PendingEntry { Group = previous?.Group, Options = previous?.Options ?? new(StringComparer.OrdinalIgnoreCase) };
        entry.Title = NullIfEmpty(title);
        entry.TvgId = Read(attributes, "tvg-id");
        entry.TvgName = Read(attributes, "tvg-name");
        entry.Logo = Read(attributes, "tvg-logo");
        entry.ChannelNumber = Read(attributes, "tvg-chno") ?? Read(attributes, "channel-number");
        entry.Group = Read(attributes, "group-title") ?? entry.Group;
        return entry;
    }

    /// <summary>Parses space-separated <c>key="value"</c> or <c>key=value</c> attributes, returning any text after the first unquoted comma.</summary>
    internal static Dictionary<string, string> ParseAttributes(ReadOnlySpan<char> text, out string title)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        title = string.Empty;
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }
            if (index >= text.Length)
            {
                break;
            }
            if (text[index] == ',')
            {
                title = text[(index + 1)..].Trim().ToString();
                break;
            }
            var keyStart = index;
            while (index < text.Length && text[index] is not ('=' or ',') && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }
            var key = text[keyStart..index].ToString();
            if (index >= text.Length || text[index] != '=')
            {
                continue;
            }
            index++;
            string value;
            if (index < text.Length && text[index] == '"')
            {
                var end = text[(index + 1)..].IndexOf('"');
                value = end < 0 ? text[(index + 1)..].ToString() : text.Slice(index + 1, end).ToString();
                index = end < 0 ? text.Length : index + end + 2;
            }
            else
            {
                var valueStart = index;
                while (index < text.Length && text[index] != ',' && !char.IsWhiteSpace(text[index]))
                {
                    index++;
                }
                value = text[valueStart..index].ToString();
            }
            if (key.Length > 0)
            {
                attributes.TryAdd(key, value.Trim());
            }
        }
        return attributes;
    }

    private static M3uEntry? CreateEntry(string line, Uri? baseUri, HashSet<string> schemes, PendingEntry pending, int ordinal)
    {
        var location = line;
        var options = new Dictionary<string, string>(pending.Options, StringComparer.OrdinalIgnoreCase);
        var pipe = line.IndexOf('|', StringComparison.Ordinal);
        if (pipe >= 0)
        {
            location = line[..pipe].Trim();
            AddPipeHeaders(options, line[(pipe + 1)..]);
        }
        var url = ResolveLocation(location, baseUri);
        if (url is null || !schemes.Contains(url.Scheme) || url.Host.Length == 0)
        {
            return null;
        }
        if (url.Fragment.Length != 0)
        {
            url = new UriBuilder(url) { Fragment = string.Empty }.Uri;
        }
        return new M3uEntry
        {
            Name = pending.Title ?? pending.TvgName ?? $"Channel {ordinal}",
            StreamUrl = url,
            TvgId = pending.TvgId,
            TvgName = pending.TvgName,
            Logo = pending.Logo,
            ChannelNumber = pending.ChannelNumber,
            Group = pending.Group,
            Options = options
        };
    }

    private static Uri? ReadGuideUrl(IReadOnlyDictionary<string, string> attributes)
    {
        var value = Read(attributes, "url-tvg") ?? Read(attributes, "x-tvg-url");
        return value?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(candidate => Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null)
            .FirstOrDefault(uri => uri is not null);
    }

    private static void AddOption(Dictionary<string, string> options, string option)
    {
        var separator = option.IndexOf('=', StringComparison.Ordinal);
        if (separator > 0)
        {
            options[option[..separator].Trim()] = option[(separator + 1)..].Trim();
        }
    }

    // Only locations with an explicit scheme are absolute. Uri would otherwise treat "/path" on Unix and "//host/path" everywhere as file URLs.
    // Relative locations with backslashes are Windows paths rather than URL references, so they are skipped.
    private static Uri? ResolveLocation(string location, Uri? baseUri)
    {
        if (HasScheme(location))
        {
            return Uri.TryCreate(location, UriKind.Absolute, out var absolute) ? absolute : null;
        }
        if (baseUri is null || location.Contains('\\', StringComparison.Ordinal) || !Uri.TryCreate(location, UriKind.Relative, out var relative))
        {
            return null;
        }
        return Uri.TryCreate(baseUri, relative, out var resolved) ? resolved : null;
    }

    private static bool HasScheme(string location)
    {
        var colon = location.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !char.IsAsciiLetter(location[0]))
        {
            return false;
        }
        for (var index = 1; index < colon; index++)
        {
            var character = location[index];
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '-' or '.'))
            {
                return false;
            }
        }
        return true;
    }

    private static void AddPipeHeaders(Dictionary<string, string> options, string headers)
    {
        foreach (var header in headers.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = header.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }
            var name = header[..separator].Trim();
            var value = Uri.UnescapeDataString(header[(separator + 1)..].Trim());
            var key = name.ToLowerInvariant() switch
            {
                "user-agent" => "http-user-agent",
                "referer" or "referrer" => "http-referrer",
                _ => $"http-header:{name}"
            };
            options[key] = value;
        }
    }

    private static string? Read(IReadOnlyDictionary<string, string> attributes, string name) =>
        attributes.TryGetValue(name, out var value) ? NullIfEmpty(value) : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class PendingEntry
    {
        public string? Title { get; set; }
        public string? TvgId { get; set; }
        public string? TvgName { get; set; }
        public string? Logo { get; set; }
        public string? ChannelNumber { get; set; }
        public string? Group { get; set; }
        public Dictionary<string, string> Options { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
