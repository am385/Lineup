using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Core.Extensibility.Guides;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lineup.Plugin.M3U;

/// <summary>Creates physical inputs whose channels come from an HTTP(S) M3U playlist.</summary>
public sealed class M3uPhysicalTunerDriver : IPhysicalTunerDriver, IPhysicalDeviceProbe, IAdapterSettingsProvider
{
    /// <summary>Gets the stable physical adapter kind.</summary>
    public const string DriverKind = "m3u";
    private readonly NetworkStreamAcquisition _media;
    private readonly Func<M3uPhysicalConfiguration, M3uHttpClient> _clients;

    /// <summary>Initializes a driver whose non-HTTP and segmented streams use admitted media processes.</summary>
    /// <param name="processFactory">The host media-process factory.</param>
    public M3uPhysicalTunerDriver(IMediaProcessFactory processFactory)
        : this(new NetworkStreamAcquisition(processFactory), configuration => new M3uHttpClient(configuration))
    {
    }

    /// <summary>Initializes controlled HTTP and media dependencies.</summary>
    internal M3uPhysicalTunerDriver(NetworkStreamAcquisition media, Func<M3uPhysicalConfiguration, M3uHttpClient> clients)
    {
        _media = media;
        _clients = clients;
    }

    /// <inheritdoc />
    public string Kind => DriverKind;

    /// <inheritdoc />
    public string DisplayName => "M3U playlist";

    /// <inheritdoc />
    public bool SupportsUserCreation => true;

    /// <inheritdoc />
    public DeviceCapabilities Capabilities { get; } = new() { HasFiniteCapacity = true, SupportsTunerStatus = true };

    /// <inheritdoc />
    public AdapterSettingsDescriptor SettingsDescriptor => new()
    {
        AdapterKind = DriverKind,
        Fields =
        [
            new()
            {
                Key = "playlistUrl", Label = PluginText.Get("PlaylistUrl"), Kind = AdapterSettingKind.Secret, IsRequired = true, CanClear = false,
                Description = PluginText.Get("PlaylistUrlHelp")
            },
            new() { Key = "userAgent", Label = PluginText.Get("UserAgent"), Kind = AdapterSettingKind.Text },
            new()
            {
                Key = "maximumStreams", Label = PluginText.Get("MaximumStreams"), Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 255, CanClear = false,
                Description = PluginText.Get("MaximumStreamsHelp")
            },
            new()
            {
                Key = "channelNumbering", Label = PluginText.Get("ChannelNumbering"), Kind = AdapterSettingKind.Choice, CanClear = false,
                Choices =
                [
                    new() { Value = M3uPhysicalConfiguration.PlaylistNumbering, Label = PluginText.Get("ChannelNumberingPlaylist") },
                    new() { Value = M3uPhysicalConfiguration.SequentialNumbering, Label = PluginText.Get("ChannelNumberingSequential") }
                ]
            },
            new()
            {
                Key = "startingChannelNumber", Label = PluginText.Get("StartingChannelNumber"), Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 999999, CanClear = false,
                Description = PluginText.Get("StartingChannelNumberHelp")
            },
            new()
            {
                Key = "skipCertificateValidation", Label = PluginText.Get("SkipCertificateValidation"), Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = PluginText.Get("PhysicalSkipCertificateValidationHelp")
            }
        ]
    };

    /// <inheritdoc />
    public AdapterConfiguration CreateDefaultConfiguration(PhysicalDeviceId deviceId) => new(Kind, JsonSerializer.SerializeToElement(new M3uPhysicalConfiguration()));

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(AdapterConfiguration configuration)
    {
        if (configuration.Kind != Kind)
        {
            return ["Invalid M3U adapter kind."];
        }
        try
        {
            return M3uPhysicalConfiguration.Read(configuration.Configuration).Validate();
        }
        catch (JsonException)
        {
            return ["M3U configuration must be a valid settings object."];
        }
    }

    /// <inheritdoc />
    public AdapterSettingsSnapshot GetSettings(AdapterConfiguration configuration)
    {
        var values = JsonSerializer.SerializeToElement(M3uPhysicalConfiguration.Read(configuration.Configuration), M3uPhysicalConfiguration.JsonOptions);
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
        var node = JsonSerializer.SerializeToNode(M3uPhysicalConfiguration.Read(configuration.Configuration), M3uPhysicalConfiguration.JsonOptions)!;
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            var field = SettingsDescriptor.Fields.SingleOrDefault(field => field.Key == edit.Key);
            if (field is null)
            {
                errors[edit.Key] = ["Unknown M3U setting."];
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
                errors[edit.Key] = ["Invalid M3U setting edit."];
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
    public ValueTask<IPhysicalTunerDevice> CreateAsync(PhysicalDeviceId deviceId, string name, AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var typed = ReadValidated(configuration);
        return ValueTask.FromResult<IPhysicalTunerDevice>(new M3uPhysicalTunerDevice(deviceId, name, typed, _clients(typed), _media));
    }

    /// <inheritdoc />
    public async ValueTask<PhysicalDeviceProbeResult> ProbeAsync(AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        using var client = _clients(ReadValidated(configuration));
        var playlist = await client.GetPlaylistAsync(cancellationToken);
        return new PhysicalDeviceProbeResult
        {
            SuggestedName = client.PlaylistUrl.Host,
            Details =
            [
                new() { Label = PluginText.Get("Probe_PlaylistHost"), Value = client.PlaylistUrl.Authority },
                new() { Label = PluginText.Get("Probe_Channels"), Value = playlist.Entries.Count.ToString(CultureInfo.InvariantCulture) },
                new() { Label = PluginText.Get("Probe_SkippedEntries"), Value = playlist.SkippedEntries.ToString(CultureInfo.InvariantCulture) },
                new() { Label = PluginText.Get("Probe_GuideAdvertised"), Value = PluginText.Get(playlist.GuideUrl is null ? "Probe_No" : "Probe_Yes") }
            ]
        };
    }

    private static bool IsValidEditValue(AdapterSettingKind kind, JsonElement value) => kind switch
    {
        AdapterSettingKind.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        AdapterSettingKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == JsonValueKind.String
    };

    private M3uPhysicalConfiguration ReadValidated(AdapterConfiguration configuration)
    {
        var errors = Validate(configuration);
        if (errors.Count != 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(configuration));
        }
        return M3uPhysicalConfiguration.Read(configuration.Configuration);
    }
}

/// <summary>Composes the M3U physical input, guide source and virtual output without depending on application settings or storage implementations.</summary>
public static class M3uServiceCollectionExtensions
{
    /// <summary>Registers the M3U playlist physical input driver.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddM3uPhysicalTuner(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => new M3uPhysicalTunerDriver(provider.GetRequiredService<IMediaProcessFactory>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPhysicalTunerDriver, M3uPhysicalTunerDriver>(provider => provider.GetRequiredService<M3uPhysicalTunerDriver>()));
        return services;
    }

    /// <summary>Registers the XMLTV guide source for M3U playlist inputs.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddM3uGuideSource(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => new M3uGuideSourceDriver(provider.GetRequiredService<IPhysicalDeviceResolver>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGuideSourceDriver, M3uGuideSourceDriver>(provider => provider.GetRequiredService<M3uGuideSourceDriver>()));
        return services;
    }

    /// <summary>Registers the standalone M3U playlist virtual output driver.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddM3uVirtualOutput(this IServiceCollection services)
    {
        services.TryAddSingleton<M3uVirtualTunerDriver>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IVirtualTunerDriver, M3uVirtualTunerDriver>(provider => provider.GetRequiredService<M3uVirtualTunerDriver>()));
        return services;
    }
}
