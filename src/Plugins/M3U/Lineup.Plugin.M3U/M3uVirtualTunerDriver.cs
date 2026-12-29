using System.Text.Json;
using System.Text.Json.Nodes;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Core.Extensibility.Streaming;

namespace Lineup.Plugin.M3U;

/// <summary>Validates standalone M3U playlist virtual outputs served by the management host or a dedicated listener.</summary>
public sealed class M3uVirtualTunerDriver : IVirtualTunerDriver, IAdapterSettingsProvider
{
    /// <summary>Gets the stable virtual adapter kind.</summary>
    public const string AdapterKind = "m3u-output";

    /// <inheritdoc />
    public string Kind => AdapterKind;

    /// <inheritdoc />
    public string DisplayName => "M3U playlist";

    /// <inheritdoc />
    public bool SupportsUserCreation => true;

    /// <inheritdoc />
    public VirtualOutputCapabilities OutputCapabilities { get; } = new()
    {
        RequiresExternalHosting = true,
        SupportedTransports = new HashSet<VirtualOutputTransport>
        {
            VirtualOutputTransport.Http,
            VirtualOutputTransport.Https
        }
    };

    /// <inheritdoc />
    public VirtualOutputApiEndpoints? GetApiEndpoints(VirtualDeviceId deviceId, AdapterConfiguration configuration)
    {
        M3uOutputConfiguration settings;
        try
        {
            settings = M3uOutputConfiguration.Read(configuration.Configuration);
        }
        catch (JsonException)
        {
            return null;
        }

        return new()
        {
            AdvertisedBaseUrl = settings.AdvertisedBaseUrl,
            ManagementRootPath = $"m3u/{deviceId.Value:D}",
            Endpoints =
            [
                new()
                {
                    Key = "playlist",
                    Label = PluginText.Get("Playlist"),
                    Description = PluginText.Get("PlaylistHelp"),
                    RelativePath = M3uOutputPlaylistBuilder.PlaylistPath,
                    Capabilities = ApiEndpointCapabilities.Copy | ApiEndpointCapabilities.Open
                }
            ]
        };
    }

    /// <inheritdoc />
    public AdapterSettingsDescriptor SettingsDescriptor => new()
    {
        AdapterKind = AdapterKind,
        Fields =
        [
            new()
            {
                Key = "advertisedBaseUrl", Label = PluginText.Get("OutputAdvertisedBaseUrl"), Kind = AdapterSettingKind.Uri,
                Description = PluginText.Get("OutputAdvertisedBaseUrlHelp")
            },
            new()
            {
                Key = "guideUrl", Label = PluginText.Get("OutputGuideUrl"), Kind = AdapterSettingKind.Uri,
                Description = PluginText.Get("OutputGuideUrlHelp")
            }
        ]
    };

    /// <inheritdoc />
    public AdapterConfiguration CreateDefaultConfiguration(VirtualDeviceId deviceId) =>
        new(Kind, JsonSerializer.SerializeToElement(new M3uOutputConfiguration()));

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(AdapterConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!string.Equals(configuration.Kind, Kind, StringComparison.Ordinal))
        {
            return [$"Expected adapter kind '{Kind}'."];
        }
        try
        {
            return M3uOutputConfiguration.Read(configuration.Configuration).Validate();
        }
        catch (JsonException)
        {
            return ["M3U output configuration must be a valid settings object."];
        }
    }

    /// <inheritdoc />
    public AdapterSettingsSnapshot GetSettings(AdapterConfiguration configuration)
    {
        var typed = M3uOutputConfiguration.Read(configuration.Configuration);
        return new AdapterSettingsSnapshot
        {
            AdapterKind = Kind,
            Values =
            [
                Snapshot("advertisedBaseUrl", typed.AdvertisedBaseUrl),
                Snapshot("guideUrl", typed.GuideUrl)
            ]
        };
    }

    /// <inheritdoc />
    public AdapterSettingsApplyResult ApplySettings(AdapterConfiguration configuration, IReadOnlyList<AdapterSettingEdit> edits)
    {
        var node = JsonSerializer.SerializeToNode(M3uOutputConfiguration.Read(configuration.Configuration), M3uOutputConfiguration.JsonOptions)!;
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            if (!SettingsDescriptor.Fields.Any(field => field.Key == edit.Key))
            {
                errors[edit.Key] = ["Unknown M3U output setting."];
            }
            else if (edit.Action == AdapterSettingEditAction.Preserve)
            {
                continue;
            }
            else if (edit.Action == AdapterSettingEditAction.Clear)
            {
                node[edit.Key] = null;
            }
            else if (edit.Action == AdapterSettingEditAction.Set && edit.Value is { ValueKind: JsonValueKind.String } value)
            {
                var text = value.GetString()!.Trim();
                node[edit.Key] = text.Length == 0 ? null : text;
            }
            else
            {
                errors[edit.Key] = ["Invalid M3U output setting edit."];
            }
        }
        if (errors.Count != 0)
        {
            return new() { Errors = errors };
        }
        var updated = new AdapterConfiguration(Kind, JsonSerializer.SerializeToElement(node));
        var validation = Validate(updated);
        if (validation.Count != 0)
        {
            return new() { Errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [""] = validation } };
        }
        return new() { Configuration = updated };
    }

    private static AdapterSettingSnapshot Snapshot(string key, string? value) => new()
    {
        Key = key,
        Value = JsonSerializer.SerializeToElement(value),
        HasValue = !string.IsNullOrEmpty(value)
    };
}
