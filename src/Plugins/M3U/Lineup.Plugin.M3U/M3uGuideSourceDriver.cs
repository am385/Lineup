using System.Text.Json;
using System.Text.Json.Nodes;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Guides;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Core.Extensibility.Guides;
using Lineup.Core.Extensibility.Streaming;

namespace Lineup.Plugin.M3U;

/// <summary>Creates XMLTV guide sources for M3U playlist inputs, using an explicit guide URL or the playlists' advertised <c>url-tvg</c>.</summary>
public sealed class M3uGuideSourceDriver : IGuideSourceDriver, IAdapterSettingsProvider, IGuideSourceRefreshPolicy
{
    /// <summary>Gets the stable guide adapter kind.</summary>
    public const string DriverKind = "m3u-xmltv";
    private readonly IPhysicalDeviceResolver _devices;
    private readonly Func<M3uGuideConfiguration, HttpMessageHandler> _handlers;

    /// <summary>Initializes a driver that resolves subscribed M3U inputs from the active physical devices.</summary>
    /// <param name="devices">Active physical devices.</param>
    public M3uGuideSourceDriver(IPhysicalDeviceResolver devices)
        : this(devices, configuration => M3uHttpClient.CreateHandler(configuration.SkipCertificateValidation))
    {
    }

    /// <summary>Initializes a driver with controlled HTTP handlers.</summary>
    internal M3uGuideSourceDriver(IPhysicalDeviceResolver devices, Func<M3uGuideConfiguration, HttpMessageHandler> handlers)
    {
        _devices = devices;
        _handlers = handlers;
    }

    /// <inheritdoc />
    public string Kind => DriverKind;

    /// <inheritdoc />
    public string DisplayName => "M3U XMLTV guide";

    /// <inheritdoc />
    public bool SupportsUserCreation => true;

    /// <inheritdoc />
    public AdapterSettingsDescriptor SettingsDescriptor { get; } = new()
    {
        AdapterKind = DriverKind,
        Fields =
        [
            new()
            {
                Key = "guideUrl", Label = "XMLTV guide URL", Kind = AdapterSettingKind.Secret,
                Description = "Optional HTTP or HTTPS XMLTV address, which may be gzip-compressed. When empty, the guide URLs advertised by the subscribed playlists are used."
            },
            new() { Key = "userAgent", Label = "HTTP user agent", Kind = AdapterSettingKind.Text },
            new()
            {
                Key = "importAllChannels", Label = "Import all guide channels", Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = "Import every XMLTV channel instead of only channels whose identifiers match a playlist tvg-id. Large guides can use significant storage."
            },
            new()
            {
                Key = "skipCertificateValidation", Label = "Skip certificate validation (insecure)", Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = "Disable certificate and hostname checks for this guide's HTTPS connections only."
            }
        ]
    };

    /// <inheritdoc />
    public TimeSpan GetRefreshInterval(TimeSpan configuredInterval) => configuredInterval;

    /// <inheritdoc />
    public AdapterConfiguration CreateDefaultConfiguration(GuideSourceId sourceId) => new(Kind, JsonSerializer.SerializeToElement(new M3uGuideConfiguration()));

    /// <inheritdoc />
    public bool SupportsPhysicalAdapter(string physicalAdapterKind) =>
        string.Equals(physicalAdapterKind, M3uPhysicalTunerDriver.DriverKind, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(AdapterConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.Kind != Kind)
        {
            return ["Invalid M3U guide adapter kind."];
        }
        try
        {
            return M3uGuideConfiguration.Read(configuration.Configuration).Validate();
        }
        catch (JsonException)
        {
            return ["M3U guide configuration must be a valid settings object."];
        }
    }

    /// <inheritdoc />
    public AdapterSettingsSnapshot GetSettings(AdapterConfiguration configuration)
    {
        var values = JsonSerializer.SerializeToElement(M3uGuideConfiguration.Read(configuration.Configuration), M3uGuideConfiguration.JsonOptions);
        return new AdapterSettingsSnapshot
        {
            AdapterKind = Kind,
            Values = SettingsDescriptor.Fields.Select(field =>
            {
                var value = values.GetProperty(field.Key);
                var hasValue = value.ValueKind != JsonValueKind.Null && (value.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(value.GetString()));
                return new AdapterSettingSnapshot { Key = field.Key, Value = field.Kind == AdapterSettingKind.Secret ? null : value.Clone(), HasValue = hasValue };
            }).ToArray()
        };
    }

    /// <inheritdoc />
    public AdapterSettingsApplyResult ApplySettings(AdapterConfiguration configuration, IReadOnlyList<AdapterSettingEdit> edits)
    {
        var node = JsonSerializer.SerializeToNode(M3uGuideConfiguration.Read(configuration.Configuration), M3uGuideConfiguration.JsonOptions)!;
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            var field = SettingsDescriptor.Fields.SingleOrDefault(field => field.Key == edit.Key);
            if (field is null)
            {
                errors[edit.Key] = ["Unknown M3U guide setting."];
            }
            else if (edit.Action == AdapterSettingEditAction.Preserve)
            {
                continue;
            }
            else if (edit.Action == AdapterSettingEditAction.Clear && field.CanClear)
            {
                node[edit.Key] = null;
            }
            else if (edit.Action == AdapterSettingEditAction.Set && edit.Value is { } value && IsValidEditValue(field.Kind, value))
            {
                node[edit.Key] = JsonNode.Parse(value.GetRawText());
            }
            else
            {
                errors[edit.Key] = ["Invalid M3U guide setting edit."];
            }
        }
        if (errors.Count != 0)
        {
            return new() { Errors = errors };
        }
        var updated = new AdapterConfiguration(Kind, JsonSerializer.SerializeToElement(node));
        var validation = Validate(updated);
        return validation.Count == 0 ? new() { Configuration = updated } : new() { Errors = new Dictionary<string, IReadOnlyList<string>> { [""] = validation } };
    }

    /// <inheritdoc />
    public ValueTask<IGuideSource> CreateAsync(GuideSourceId sourceId, AdapterConfiguration configuration, IReadOnlyList<PhysicalDeviceId> physicalDeviceIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(physicalDeviceIds);
        var errors = Validate(configuration);
        if (errors.Count != 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(configuration));
        }
        if (physicalDeviceIds.Count == 0)
        {
            throw new ArgumentException("An M3U guide source requires at least one M3U playlist input.", nameof(physicalDeviceIds));
        }
        var devices = physicalDeviceIds.Distinct().Select(deviceId => _devices.GetRequired(deviceId) as M3uPhysicalTunerDevice
            ?? throw new InvalidOperationException($"Physical device {deviceId} is not an M3U playlist input.")).ToArray();
        var typed = M3uGuideConfiguration.Read(configuration.Configuration);
        return ValueTask.FromResult<IGuideSource>(new M3uGuideSource(sourceId, typed, devices, () => _handlers(typed)));
    }

    private static bool IsValidEditValue(AdapterSettingKind kind, JsonElement value) => kind switch
    {
        AdapterSettingKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == JsonValueKind.String
    };
}
