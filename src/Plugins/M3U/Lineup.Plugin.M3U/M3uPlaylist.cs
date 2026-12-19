namespace Lineup.Plugin.M3U;

/// <summary>One parsed or formatted M3U playlist.</summary>
public sealed record M3uPlaylist
{
    /// <summary>Gets playlist entries in source order.</summary>
    public required IReadOnlyList<M3uEntry> Entries { get; init; }

    /// <summary>Gets the optional XMLTV guide URL advertised by the playlist header.</summary>
    public Uri? GuideUrl { get; init; }

    /// <summary>Gets the number of source entries skipped because their stream URL was missing, invalid or unsupported.</summary>
    public int SkippedEntries { get; init; }
}

/// <summary>One M3U channel entry.</summary>
public sealed record M3uEntry
{
    /// <summary>Gets the display name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the absolute stream URL.</summary>
    public required Uri StreamUrl { get; init; }

    /// <summary>Gets the XMLTV channel identifier from <c>tvg-id</c>.</summary>
    public string? TvgId { get; init; }

    /// <summary>Gets the guide display name from <c>tvg-name</c>.</summary>
    public string? TvgName { get; init; }

    /// <summary>Gets the channel logo URL from <c>tvg-logo</c>.</summary>
    public string? Logo { get; init; }

    /// <summary>Gets the channel number from <c>tvg-chno</c> or <c>channel-number</c>.</summary>
    public string? ChannelNumber { get; init; }

    /// <summary>Gets the group from <c>group-title</c> or <c>#EXTGRP</c>.</summary>
    public string? Group { get; init; }

    /// <summary>Gets player options such as <c>http-user-agent</c> from <c>#EXTVLCOPT</c> lines.</summary>
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
