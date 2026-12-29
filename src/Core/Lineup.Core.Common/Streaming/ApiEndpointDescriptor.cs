namespace Lineup.Core.Common.Streaming;

/// <summary>Describes the actions supported by a client-facing API endpoint.</summary>
[Flags]
public enum ApiEndpointCapabilities
{
    /// <summary>The endpoint is informational only.</summary>
    None = 0,

    /// <summary>The plain endpoint URL can be copied for client setup.</summary>
    Copy = 1,

    /// <summary>The endpoint can be opened in a browser.</summary>
    Open = 2,

    /// <summary>The endpoint offers a content download.</summary>
    Download = 4,

    /// <summary>Using the endpoint requires a separately issued access grant.</summary>
    RequiresAccessGrant = 8
}

/// <summary>Describes one client-facing API relative to its output root.</summary>
public sealed record ApiEndpointDescriptor
{
    /// <summary>Gets the stable identifier for this endpoint within the output.</summary>
    public required string Key { get; init; }

    /// <summary>Gets the endpoint label resolved for the current UI culture.</summary>
    public required string Label { get; init; }

    /// <summary>Gets optional endpoint guidance resolved for the current UI culture.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the escaped, root-relative path without a leading slash, query, or fragment. May be empty or include literal route placeholders.</summary>
    public required string RelativePath { get; init; }

    /// <summary>Gets the supported actions and access requirements.</summary>
    public ApiEndpointCapabilities Capabilities { get; init; } = ApiEndpointCapabilities.Copy;

    /// <summary>Gets the optional escaped query string, without the leading question mark, for opening the endpoint.</summary>
    public string? OpenQuery { get; init; }

    /// <summary>Gets the optional escaped query string, without the leading question mark, for downloading the endpoint content.</summary>
    public string? DownloadQuery { get; init; }
}

/// <summary>Describes the endpoints and hosting paths for a configured virtual output.</summary>
public sealed record VirtualOutputApiEndpoints
{
    /// <summary>Gets an optional advertised management base URL, before the output root path is applied.</summary>
    public string? AdvertisedBaseUrl { get; init; }

    /// <summary>Gets the escaped path from the management base to the output root, without a leading slash.</summary>
    public string ManagementRootPath { get; init; } = string.Empty;

    /// <summary>Gets the escaped path from the dedicated listener base to the output root, without a leading slash.</summary>
    public string DedicatedRootPath { get; init; } = string.Empty;

    /// <summary>Gets the endpoints exposed under either hosting root.</summary>
    public required IReadOnlyList<ApiEndpointDescriptor> Endpoints { get; init; }
}
