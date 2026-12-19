using System.Globalization;
using Lineup.Plugin.GuideOutputs.Xmltv.Plugin;
using Lineup.Plugin.LineupLink.Protocol;
using Lineup.Plugin.M3U;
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
    /// <param name="text">The UI string localizer.</param>
    /// <returns>The endpoints, or an empty list when the output is disabled or its listener address is incomplete.</returns>
    public static IReadOnlyList<ApiEndpoint> ForVirtualDevice(VirtualDeviceSettingsModel device, Uri managementBaseUri, IStringLocalizer<UiStrings> text)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(managementBaseUri);
        ArgumentNullException.ThrowIfNull(text);
        if (!device.Enabled)
        {
            return [];
        }
        var managementRoot = EnsureTrailingSlash(managementBaseUri);
        Uri? listenerRoot = null;
        if (device.UseDedicatedListener)
        {
            listenerRoot = TryCreateRoot(device.EffectivePublicBaseUri);
            if (listenerRoot is null)
            {
                return [];
            }
        }
        if (device.IsWebPlayer)
        {
            var mediaPath = listenerRoot is null ? "api/stream/cmaf/" : "media/";
            var start = (listenerRoot ?? managementRoot).AbsoluteUri + mediaPath + "start/{channel}";
            return [new ApiEndpoint { Key = "cmaf-start", Label = text["Settings_EndpointCmafStart"], Description = text["Settings_EndpointCmafStartHelp"], Url = start }];
        }
        if (device.IsHdHomeRun)
        {
            var root = listenerRoot ?? CreateHdHomeRunManagementRoot(device, managementRoot);
            return root is null ? [] : CreateHdHomeRunEndpoints(root, text);
        }
        if (device.IsLineupLink)
        {
            var root = listenerRoot ?? TryCreateRoot(device.LinkPublicBaseUrl) ?? managementRoot;
            var api = new Uri(root, LineupLinkProtocol.DevicePath(device.Id.Value).TrimStart('/') + "/").AbsoluteUri;
            return [new ApiEndpoint { Key = "lineup-link", Label = text["Settings_EndpointLineupLinkApi"], Description = text["Settings_EndpointLineupLinkApiHelp"], Url = api }];
        }
        if (device.IsM3uOutput)
        {
            var root = listenerRoot ?? new Uri(ReadM3uAdvertisedBaseUri(device) ?? managementRoot, $"m3u/{device.Id.Value:D}/");
            var playlist = new Uri(root, M3uOutputPlaylistBuilder.PlaylistPath).AbsoluteUri;
            return [new ApiEndpoint { Key = "playlist", Label = text["Settings_EndpointPlaylist"], Description = text["Settings_EndpointPlaylistHelp"], Url = playlist, OpenUrl = playlist }];
        }
        return [];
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
        if (!output.Enabled)
        {
            return [];
        }
        var managementRoot = EnsureTrailingSlash(managementBaseUri);
        if (output.IsBuiltIn && string.Equals(output.Kind, XmltvGuideOutputDriver.AdapterKind, StringComparison.OrdinalIgnoreCase))
        {
            return [CreateGuideEndpoint("primary", text["Settings_PrimaryEndpointLabel"], text["Settings_GlobalXmltvEndpointHelp"], new Uri(managementRoot, "api/xmltv"))];
        }
        var endpoints = new List<ApiEndpoint>();
        var key = output.Key.Trim();
        if (key.Length > 0)
        {
            endpoints.Add(CreateGuideEndpoint("primary", text["Settings_PrimaryEndpointLabel"], null, new Uri(managementRoot, $"api/guide-outputs/{Uri.EscapeDataString(key)}")));
        }
        var stableId = new Uri(managementRoot, $"api/guide-outputs/{output.Id}");
        endpoints.Add(CreateGuideEndpoint("stable-id", text["Settings_StableIdEndpointLabel"], text["Settings_StableIdEndpointHelp"], stableId));
        return endpoints;
    }

    private static ApiEndpoint CreateGuideEndpoint(string key, string label, string? description, Uri endpoint) => new()
    {
        Key = key,
        Label = label,
        Description = description,
        Url = endpoint.AbsoluteUri,
        OpenUrl = $"{endpoint.AbsoluteUri}?download=false",
        DownloadUrl = $"{endpoint.AbsoluteUri}?download=true"
    };

    private static IReadOnlyList<ApiEndpoint> CreateHdHomeRunEndpoints(Uri root, IStringLocalizer<UiStrings> text)
    {
        ApiEndpoint Document(string key, string label, string path)
        {
            var url = new Uri(root, path).AbsoluteUri;
            return new ApiEndpoint { Key = key, Label = text[label], Url = url, OpenUrl = url };
        }
        return
        [
            new ApiEndpoint { Key = "device", Label = text["Settings_EndpointDeviceUrl"], Description = text["Settings_EndpointDeviceUrlHelp"], Url = root.AbsoluteUri },
            Document("discover", "Settings_EndpointDiscovery", "discover.json"),
            Document("lineup-json", "Settings_EndpointLineupJson", "lineup.json"),
            Document("lineup-m3u", "Settings_EndpointLineupM3u", "lineup.m3u")
        ];
    }

    private static Uri? CreateHdHomeRunManagementRoot(VirtualDeviceSettingsModel device, Uri managementRoot)
    {
        var root = TryCreateRoot(device.AdvertisedBaseUrl) ?? managementRoot;
        var deviceIdText = TopologySettingsEditor.NormalizeExternalDeviceId(device);
        if (!HdHomeRunProxyIdentity.IsValidDeviceId(deviceIdText))
        {
            return null;
        }
        var deviceId = uint.Parse(deviceIdText, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return HdHomeRunProxyProfileResolver.GetProfileBaseUri(root, deviceId, isPrimary: false);
    }

    private static Uri? ReadM3uAdvertisedBaseUri(VirtualDeviceSettingsModel device) =>
        AdapterConfigurationReader.TryRead(device.AdapterConfiguration, M3uOutputConfiguration.Read)?.GetAdvertisedBaseUri();

    private static Uri? TryCreateRoot(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Query.Length > 0)
        {
            return null;
        }
        return EnsureTrailingSlash(uri);
    }

    private static Uri EnsureTrailingSlash(Uri uri) => uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
}
