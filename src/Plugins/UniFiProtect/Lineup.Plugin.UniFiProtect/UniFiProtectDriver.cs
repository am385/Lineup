using System.Text.Json;
using System.Text.Json.Nodes;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lineup.Plugin.UniFiProtect;

/// <summary>Creates physical inputs backed by a local Protect console.</summary>
public sealed class UniFiProtectDriver : IPhysicalTunerDriver, IPhysicalDeviceProbe, IAdapterSettingsProvider
{
    /// <summary>Gets the stable physical adapter kind.</summary>
    public const string DriverKind = "unifi-protect";
    private readonly ProtectChannelNumbers _numbers;
    private readonly NetworkStreamAcquisition _media;
    private readonly VideoGridCompositor? _compositor;
    private readonly Func<UniFiProtectConfiguration, UniFiProtectClient> _clients;

    /// <summary>Initializes a driver with host-owned persistent storage and admitted media processes.</summary>
    public UniFiProtectDriver(string stateDirectory, IMediaProcessFactory processFactory, Microsoft.Extensions.Logging.ILogger? logger = null)
        : this(new ProtectChannelNumbers(stateDirectory), new NetworkStreamAcquisition(processFactory), configuration => new UniFiProtectClient(configuration),
            new VideoGridCompositor(processFactory, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
    {
    }

    /// <summary>Initializes controlled protocol and media dependencies.</summary>
    internal UniFiProtectDriver(ProtectChannelNumbers numbers, NetworkStreamAcquisition media, Func<UniFiProtectConfiguration, UniFiProtectClient> clients, VideoGridCompositor? compositor = null)
    {
        _numbers = numbers;
        _media = media;
        _compositor = compositor;
        _clients = clients;
    }

    /// <inheritdoc />
    public string Kind => DriverKind;
    /// <inheritdoc />
    public string DisplayName => "UniFi Protect";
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
            new() { Key = "baseUrl", Label = PluginText.Get("BaseUrl"), Kind = AdapterSettingKind.Uri, IsRequired = true, CanClear = false },
            new() { Key = "apiKey", Label = PluginText.Get("ApiKey"), Kind = AdapterSettingKind.Secret, IsRequired = true, CanClear = false },
            new()
            {
                Key = "quality", Label = PluginText.Get("Quality"), Kind = AdapterSettingKind.Choice, CanClear = false,
                Choices =
                [
                    new() { Value = "high", Label = PluginText.Get("QualityHigh") },
                    new() { Value = "medium", Label = PluginText.Get("QualityMedium") },
                    new() { Value = "low", Label = PluginText.Get("QualityLow") }
                ]
            },
            new()
            {
                Key = "startingChannelNumber", Label = PluginText.Get("StartingChannelNumber"), Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 999999, CanClear = false,
                Description = PluginText.Get("StartingChannelNumberHelp")
            },
            new() { Key = "maximumStreams", Label = PluginText.Get("MaximumStreams"), Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 255, CanClear = false },
            new()
            {
                Key = "createRtspsStreamsIfMissing", Label = PluginText.Get("CreateRtspsStreamsIfMissing"), Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = PluginText.Get("CreateRtspsStreamsIfMissingHelp")
            },
            new() { Key = "enableLiveViews", Label = PluginText.Get("EnableLiveViews"), Kind = AdapterSettingKind.Boolean, CanClear = false },
            new() { Key = "liveViewMajorChannelNumber", Label = PluginText.Get("LiveViewMajorChannelNumber"), Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 999999 },
            new()
            {
                Key = "certificateAuthorityFile", Label = PluginText.Get("CertificateAuthorityFile"), Kind = AdapterSettingKind.FilePath,
                Description = PluginText.Get("CertificateAuthorityFileHelp")
            },
            new()
            {
                Key = "skipCertificateValidation", Label = PluginText.Get("SkipCertificateValidation"), Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = PluginText.Get("SkipCertificateValidationHelp")
            },
            new() { Key = "telemetryUsername", Label = PluginText.Get("TelemetryUsername"), Kind = AdapterSettingKind.Text },
            new() { Key = "telemetryPassword", Label = PluginText.Get("TelemetryPassword"), Kind = AdapterSettingKind.Secret }
        ]
    };

    /// <inheritdoc />
    public AdapterConfiguration CreateDefaultConfiguration(PhysicalDeviceId deviceId) => new(Kind, JsonSerializer.SerializeToElement(new UniFiProtectConfiguration()));

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(AdapterConfiguration configuration)
    {
        if (configuration.Kind != Kind)
        {
            return ["Invalid Protect adapter kind."];
        }
        try
        {
            return UniFiProtectConfiguration.Read(configuration.Configuration).Validate();
        }
        catch (JsonException)
        {
            return ["Protect configuration must be a valid settings object."];
        }
    }

    /// <inheritdoc />
    public AdapterSettingsSnapshot GetSettings(AdapterConfiguration configuration)
    {
        var typed = UniFiProtectConfiguration.Read(configuration.Configuration);
        var values = JsonSerializer.SerializeToElement(typed, UniFiProtectConfiguration.JsonOptions);
        return new AdapterSettingsSnapshot
        {
            AdapterKind = Kind,
            Values = SettingsDescriptor.Fields.Select(field => new AdapterSettingSnapshot
            {
                Key = field.Key,
                Value = field.Kind == AdapterSettingKind.Secret ? null : values.GetProperty(field.Key).Clone(),
                HasValue = values.GetProperty(field.Key) is { ValueKind: not JsonValueKind.Null } value &&
                    (value.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(value.GetString()))
            }).ToArray()
        };
    }

    /// <inheritdoc />
    public AdapterSettingsApplyResult ApplySettings(AdapterConfiguration configuration, IReadOnlyList<AdapterSettingEdit> edits)
    {
        var node = JsonSerializer.SerializeToNode(UniFiProtectConfiguration.Read(configuration.Configuration), UniFiProtectConfiguration.JsonOptions)!;
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            var field = SettingsDescriptor.Fields.SingleOrDefault(field => field.Key == edit.Key);
            if (field is null)
            {
                errors[edit.Key] = ["Unknown Protect setting."];
            }
            else if (edit.Action == AdapterSettingEditAction.Preserve)
            {
                continue;
            }
            else if (edit.Action == AdapterSettingEditAction.Clear && field.CanClear)
            {
                node[edit.Key] = null;
            }
            else if (edit.Action == AdapterSettingEditAction.Set && edit.Value is { } value &&
                (field.Kind switch
                {
                    AdapterSettingKind.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                    AdapterSettingKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    _ => value.ValueKind == JsonValueKind.String
                }))
            {
                node[edit.Key] = JsonNode.Parse(value.GetRawText());
            }
            else
            {
                errors[edit.Key] = ["Invalid Protect setting edit."];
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
    public async ValueTask<IPhysicalTunerDevice> CreateAsync(PhysicalDeviceId deviceId, string name, AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var typed = ReadValidated(configuration);
        var client = _clients(typed);
        try
        {
            var version = await client.GetVersionAsync(cancellationToken);
            return new UniFiProtectDevice(deviceId, name, typed, version, client, _numbers, _media, _compositor);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<PhysicalDeviceProbeResult> ProbeAsync(AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        using var client = _clients(ReadValidated(configuration));
        var version = await client.GetVersionAsync(cancellationToken);
        var cameras = await client.GetCamerasAsync(cancellationToken);
        var consoleName = await client.GetConsoleNameAsync(cancellationToken);
        return new PhysicalDeviceProbeResult
        {
            SuggestedName = consoleName ?? DisplayName,
            Details =
            [
                new() { Label = PluginText.Get("Probe_ConsoleName"), Value = consoleName ?? PluginText.Get("Probe_ConsoleNameUnavailable") },
                new() { Label = PluginText.Get("Probe_ProtectVersion"), Value = version },
                new() { Label = PluginText.Get("Probe_Cameras"), Value = cameras.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                new() { Label = PluginText.Get("Probe_SignalTelemetry"), Value = PluginText.Get("Probe_SignalTelemetryUnavailable") }
            ]
        };
    }

    private UniFiProtectConfiguration ReadValidated(AdapterConfiguration configuration)
    {
        var errors = Validate(configuration);
        return errors.Count == 0 ? UniFiProtectConfiguration.Read(configuration.Configuration) : throw new ArgumentException(string.Join(" ", errors), nameof(configuration));
    }
}

/// <summary>Composes the Protect physical input without depending on application settings or storage implementations.</summary>
public static class UniFiProtectServiceCollectionExtensions
{
    /// <summary>Registers a local Protect driver using an application-owned directory for non-secret channel assignments.</summary>
    public static IServiceCollection AddUniFiProtect(this IServiceCollection services, string stateDirectory)
    {
        services.TryAddSingleton<UniFiProtectDriver>(provider => new UniFiProtectDriver(stateDirectory, provider.GetRequiredService<IMediaProcessFactory>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<UniFiProtectDriver>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPhysicalTunerDriver, UniFiProtectDriver>(provider => provider.GetRequiredService<UniFiProtectDriver>()));
        return services;
    }
}
