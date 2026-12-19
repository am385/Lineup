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
        },
        ProtocolPaths =
        [
            "/" + M3uOutputPlaylistBuilder.PlaylistPath,
            "/" + M3uOutputPlaylistBuilder.StreamPathPrefix + "{channel}"
        ]
    };

    /// <inheritdoc />
    public AdapterSettingsDescriptor SettingsDescriptor { get; } = new()
    {
        AdapterKind = AdapterKind,
        Fields =
        [
            new()
            {
                Key = "advertisedBaseUrl", Label = "Advertised base URL", Kind = AdapterSettingKind.Uri,
                Description = "Optional externally reachable Lineup root URL used for playlist links when served by the management host."
            },
            new()
            {
                Key = "guideUrl", Label = "XMLTV guide URL", Kind = AdapterSettingKind.Uri,
                Description = "Optional XMLTV address advertised to clients in the playlist header, such as a Lineup guide output."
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
