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
    public AdapterSettingsDescriptor SettingsDescriptor { get; } = new()
    {
        AdapterKind = DriverKind,
        Fields =
        [
            new() { Key = "baseUrl", Label = "Console HTTPS URL", Kind = AdapterSettingKind.Uri, IsRequired = true, CanClear = false },
            new() { Key = "apiKey", Label = "Integration API key", Kind = AdapterSettingKind.Secret, IsRequired = true, CanClear = false },
            new()
            {
                Key = "quality", Label = "Stream quality", Kind = AdapterSettingKind.Choice, CanClear = false,
                Choices = [new() { Value = "high", Label = "High" }, new() { Value = "medium", Label = "Medium" }, new() { Value = "low", Label = "Low" }]
            },
            new()
            {
                Key = "startingChannelNumber", Label = "Assigned major channel number", Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 999999, CanClear = false,
                Description = "Cameras use <assigned channel>.<stable camera number>. Changing this major channel renumbers all cameras without changing their identities or minor numbers."
            },
            new() { Key = "maximumStreams", Label = "Maximum source streams", Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 255, CanClear = false },
            new()
            {
                Key = "createRtspsStreamsIfMissing", Label = "Create RTSPS stream if not available on selected camera", Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = "Only when tuning, permit enabling the selected quality in Protect. Requires API write permission; streams are not deleted when playback stops."
            },
            new() { Key = "enableLiveViews", Label = "Enable Live Views", Kind = AdapterSettingKind.Boolean, CanClear = false },
            new() { Key = "liveViewMajorChannelNumber", Label = "Live View major channel number", Kind = AdapterSettingKind.Integer, Minimum = 1, Maximum = 999999 },
            new() { Key = "certificateAuthorityFile", Label = "Trusted CA PEM file", Kind = AdapterSettingKind.FilePath },
            new()
            {
                Key = "skipCertificateValidation", Label = "Skip certificate validation (insecure)", Kind = AdapterSettingKind.Boolean, CanClear = false,
                Description = "Disable certificate and hostname checks for this device's HTTPS and RTSPS connections only. An impersonated console can steal credentials. CA files are ignored while enabled."
            },
            new() { Key = "telemetryUsername", Label = "Private telemetry local user", Kind = AdapterSettingKind.Text },
            new() { Key = "telemetryPassword", Label = "Private telemetry password", Kind = AdapterSettingKind.Secret }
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
                new() { Label = "Console name", Value = consoleName ?? "Not provided by Protect" },
                new() { Label = "Protect version", Value = version },
                new() { Label = "Cameras", Value = cameras.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                new() { Label = "Signal telemetry", Value = "Requires optional private local telemetry; unavailable values are not synthesized." }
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
