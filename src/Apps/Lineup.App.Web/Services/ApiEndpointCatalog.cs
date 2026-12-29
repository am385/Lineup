using System.Text.Json;
using Microsoft.Extensions.Localization;

namespace Lineup.App.Web.Services;

/// <summary>Describes one client-facing address published by an output.</summary>
public sealed record ApiEndpoint
{
    /// <summary>Gets the stable endpoint identifier used for markup and tests.</summary>
    public required string Key { get; init; }

    /// <summary>Gets the localized endpoint name.</summary>
    public required string Label { get; init; }

    /// <summary>Gets optional localized guidance for the endpoint.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the absolute address clients use.</summary>
    public required string Url { get; init; }

    /// <summary>Gets the supported actions and access requirements.</summary>
    public ApiEndpointCapabilities Capabilities { get; init; } = ApiEndpointCapabilities.Copy;

    /// <summary>Gets an optional absolute address that opens the endpoint in a browser.</summary>
    public string? OpenUrl { get; init; }

    /// <summary>Gets an optional absolute address that downloads the endpoint content.</summary>
    public string? DownloadUrl { get; init; }
}

/// <summary>Builds the client-facing endpoints shown for virtual devices and guide outputs from their edited settings.</summary>
public static class ApiEndpointCatalog
{
    /// <summary>Gets the endpoints a virtual device publishes for its selected hosting mode.</summary>
    /// <param name="device">The edited virtual device.</param>
    /// <param name="managementBaseUri">The management UI root used when no advertised address is configured.</param>
    /// <param name="driver">The registered driver for the edited output, if present.</param>
    /// <returns>The endpoints, or an empty list when the output does not have a usable description or base URL, or its driver cannot describe the edited configuration.</returns>
    public static IReadOnlyList<ApiEndpoint> ForVirtualDevice(VirtualDeviceSettingsModel device, Uri managementBaseUri, IVirtualTunerDriver? driver)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(managementBaseUri);
        if (!device.Enabled || driver is null)
        {
            return [];
        }
        var listenerRoot = device.UseDedicatedListener ? TryGetListenerRoot(device) : null;
        if (device.UseDedicatedListener && listenerRoot is null)
        {
            return [];
        }

        VirtualOutputApiEndpoints? description;
        try
        {
            description = driver.GetApiEndpoints(device.Id, TopologySettingsEditor.BuildVirtualAdapter(device, includeAccessGrants: false));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException or FormatException)
        {
            // Endpoint previews are rendered from in-progress edits; a plugin that cannot describe them must not break the Settings circuit.
            return [];
        }

        if (description is null)
        {
            return [];
        }

        var root = listenerRoot ?? TryCreateRoot(description.AdvertisedBaseUrl) ?? TryNormalizeRoot(managementBaseUri);
        var path = device.UseDedicatedListener ? description.DedicatedRootPath : description.ManagementRootPath;
        return root is null ? [] : Resolve(AppendRootPath(root, path), description.Endpoints);
    }

    /// <summary>Gets the endpoints that serve a guide output.</summary>
    /// <param name="output">The edited guide output.</param>
    /// <param name="managementBaseUri">The management UI root that serves guide outputs.</param>
    /// <param name="text">The UI string localizer.</param>
    /// <returns>The endpoints, or an empty list when the output is disabled.</returns>
    public static IReadOnlyList<ApiEndpoint> ForGuideOutput(GuideOutputSettingsModel output, Uri managementBaseUri, IStringLocalizer<UiStrings> text)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(managementBaseUri);
        ArgumentNullException.ThrowIfNull(text);
        var root = TryNormalizeRoot(managementBaseUri);
        return root is null ? [] : Resolve(root, GuideOutputEndpoints.Describe(output, text));
    }

    private static IReadOnlyList<ApiEndpoint> Resolve(string root, IReadOnlyList<ApiEndpointDescriptor> descriptors) => descriptors.Select(descriptor =>
    {
        // Paths are already URI-escaped except for literal placeholders in copyable route templates.
        var url = root + descriptor.RelativePath;
        return new ApiEndpoint
        {
            Key = descriptor.Key,
            Label = descriptor.Label,
            Description = descriptor.Description,
            Url = url,
            Capabilities = descriptor.Capabilities,
            OpenUrl = descriptor.Capabilities.HasFlag(ApiEndpointCapabilities.Open) ? AddQuery(url, descriptor.OpenQuery) : null,
            DownloadUrl = descriptor.Capabilities.HasFlag(ApiEndpointCapabilities.Download) ? AddQuery(url, descriptor.DownloadQuery) : null
        };
    }).ToArray();

    private static string AppendRootPath(string root, string path) => path.Length == 0 ? root : root + path.TrimEnd('/') + "/";

    private static string AddQuery(string url, string? query) => string.IsNullOrEmpty(query) ? url : $"{url}?{query}";

    private static string? TryGetListenerRoot(VirtualDeviceSettingsModel device)
    {
        if (device.ListenerPort is < 1 or > 65_535 || TopologySettingsEditor.SplitList(device.ListenerAddresses).Count == 0)
        {
            return null;
        }
        return TryCreateRoot(device.EffectivePublicBaseUri);
    }

    private static string? TryCreateRoot(string? value) => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ? TryNormalizeRoot(uri) : null;

    private static string? TryNormalizeRoot(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return null;
        }
        return uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
    }
}
