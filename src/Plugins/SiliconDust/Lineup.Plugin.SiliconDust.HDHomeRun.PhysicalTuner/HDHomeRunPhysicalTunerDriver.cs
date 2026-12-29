using System.Text.Json;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Extensibility.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Plugin.SiliconDust.HDHomeRun.Device;
using Lineup.Plugin.SiliconDust.HDHomeRun.Device.Models;
using Microsoft.Extensions.Logging;

namespace Lineup.Plugin.SiliconDust.HDHomeRun.PhysicalTuner;

/// <summary>
/// Creates physical HDHomeRun tuner devices.
/// </summary>
public sealed class HDHomeRunPhysicalTunerDriver : IPhysicalTunerDriver, IPhysicalDeviceProbe, IAdapterSettingsProvider
{
    /// <summary>Gets the stable adapter kind.</summary>
    public const string DriverKind = "hdhomerun";

    /// <summary>Gets the default local-network HDHomeRun hostname.</summary>
    public const string DefaultAddress = "hdhomerun.local";

    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly HDHomeRunService _deviceService;

    /// <summary>
    /// Initializes a new instance of the <see cref="HDHomeRunPhysicalTunerDriver"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Factory for device HTTP clients.</param>
    /// <param name="loggerFactory">Factory for adapter loggers.</param>
    /// <param name="deviceService">Provides native HDHomeRun status and control.</param>
    public HDHomeRunPhysicalTunerDriver(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory, HDHomeRunService deviceService)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _deviceService = deviceService;
    }

    /// <summary>Gets the kind.</summary>
    public string Kind => DriverKind;

    /// <summary>Gets the display name.</summary>
    public string DisplayName => "HDHomeRun";

    /// <summary>Gets the supports user creation.</summary>
    public bool SupportsUserCreation => true;

    /// <summary>Gets the capabilities.</summary>
    public DeviceCapabilities Capabilities { get; } = new()
    {
        HasFiniteCapacity = true,
        SupportsTunerStatus = true,
        SupportsTunerControl = true,
        SupportsHardwareTranscoding = false
    };

    /// <summary>Gets the settings descriptor localized for the current UI culture.</summary>
    public AdapterSettingsDescriptor SettingsDescriptor => new()
    {
        AdapterKind = DriverKind,
        Fields =
        [
            new AdapterSettingDescriptor
            {
                Key = "address",
                Label = PluginText.Get("Address"),
                Description = PluginText.Get("AddressHelp"),
                Kind = AdapterSettingKind.Text,
                IsRequired = true,
                CanClear = false
            },
            new AdapterSettingDescriptor
            {
                Key = "transcodeProfile",
                Label = PluginText.Get("TranscodeProfile"),
                Description = PluginText.Get("TranscodeProfileHelp"),
                Kind = AdapterSettingKind.Choice,
                IsRequired = true,
                CanClear = false,
                Choices =
                [
                    new() { Value = "default", Label = PluginText.Get("TranscodeProfileDefault") },
                    new() { Value = "heavy", Label = PluginText.Get("TranscodeProfileHeavy") },
                    new() { Value = "mobile", Label = PluginText.Get("TranscodeProfileMobile") },
                    new() { Value = "internet540", Label = "Internet 540p30" },
                    new() { Value = "internet480", Label = "Internet 480p30" },
                    new() { Value = "internet360", Label = "Internet 360p30" },
                    new() { Value = "internet240", Label = "Internet 240p30" }
                ]
            }
        ]
    };

    /// <summary>Creates default configuration.</summary>
    /// <param name="deviceId">Identity of the target device.</param>
    /// <returns>The operation's result.</returns>
    public AdapterConfiguration CreateDefaultConfiguration(PhysicalDeviceId deviceId) =>
        new(DriverKind, JsonSerializer.SerializeToElement(new HDHomeRunPhysicalTunerConfiguration { Address = DefaultAddress }));

    /// <summary>Gets settings.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <returns>The operation's result.</returns>
    public AdapterSettingsSnapshot GetSettings(AdapterConfiguration configuration)
    {
        var typed = configuration.Configuration.Deserialize<HDHomeRunPhysicalTunerConfiguration>(_serializerOptions);
        return new AdapterSettingsSnapshot
        {
            AdapterKind = Kind,
            Values =
            [
                new AdapterSettingSnapshot
                {
                    Key = "address",
                    Value = JsonSerializer.SerializeToElement(typed?.Address ?? string.Empty),
                    HasValue = !string.IsNullOrWhiteSpace(typed?.Address)
                },
                new AdapterSettingSnapshot
                {
                    Key = "transcodeProfile",
                    Value = JsonSerializer.SerializeToElement(typed?.TranscodeProfile ?? "default"),
                    HasValue = true
                }
            ]
        };
    }

    /// <summary>Applies settings.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <param name="edits">The edits value.</param>
    /// <returns>The operation's result.</returns>
    public AdapterSettingsApplyResult ApplySettings(AdapterConfiguration configuration, IReadOnlyList<AdapterSettingEdit> edits)
    {
        var current = configuration.Configuration.Deserialize<HDHomeRunPhysicalTunerConfiguration>(_serializerOptions)
            ?? new HDHomeRunPhysicalTunerConfiguration { Address = DefaultAddress };
        var address = current.Address;
        var transcodeProfile = current.TranscodeProfile;
        var errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            if (string.Equals(edit.Key, "transcodeProfile", StringComparison.Ordinal))
            {
                if (edit.Action == AdapterSettingEditAction.Preserve)
                {
                    continue;
                }
                if (edit.Action != AdapterSettingEditAction.Set ||
                    edit.Value is not JsonElement profileValue ||
                    profileValue.ValueKind != JsonValueKind.String ||
                    !HDHomeRunPhysicalTunerConfiguration.IsValidProfile(profileValue.GetString()))
                {
                    errors[edit.Key] = ["Select Device default or a documented EXTEND video profile."];
                    continue;
                }
                transcodeProfile = profileValue.GetString()!;
                continue;
            }
            if (!string.Equals(edit.Key, "address", StringComparison.Ordinal))
            {
                errors[edit.Key] = ["Unknown setting."];
                continue;
            }

            if (edit.Action == AdapterSettingEditAction.Preserve)
            {
                continue;
            }
            if (edit.Action != AdapterSettingEditAction.Set ||
                edit.Value is not JsonElement value ||
                value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
            {
                errors[edit.Key] = ["Device address is required."];
                continue;
            }
            address = value.GetString()!.Trim();
        }

        if (errors.Count > 0)
        {
            return new AdapterSettingsApplyResult { Errors = errors };
        }
        var updated = new AdapterConfiguration(Kind, JsonSerializer.SerializeToElement(current with { Address = address, TranscodeProfile = transcodeProfile }));
        var validation = Validate(updated);
        return validation.Count == 0
            ? new AdapterSettingsApplyResult { Configuration = updated }
            : new AdapterSettingsApplyResult { Errors = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["address"] = validation } };
    }

    /// <summary>Validates the HDHomeRun physical tuner driver.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <returns>The operation's result.</returns>
    public IReadOnlyList<string> Validate(AdapterConfiguration configuration)
    {
        var errors = new List<string>();
        if (!string.Equals(configuration.Kind, Kind, StringComparison.Ordinal))
        {
            errors.Add($"Adapter kind must be '{Kind}'.");
        }

        HDHomeRunPhysicalTunerConfiguration? typedConfiguration = null;
        try
        {
            typedConfiguration = configuration.Configuration.Deserialize<HDHomeRunPhysicalTunerConfiguration>(_serializerOptions);
        }
        catch (JsonException)
        {
            errors.Add("Configuration must be an object containing a string address.");
        }

        if (typedConfiguration is null)
        {
            if (errors.Count == 0)
            {
                errors.Add("Configuration must be an object containing a string address.");
            }
        }
        else if (!TryCreateBaseAddress(typedConfiguration.Address, out _))
        {
            errors.Add("Address must be a host name, IP address, or absolute HTTP or HTTPS address without a path, query, or fragment.");
        }
        if (typedConfiguration is not null && !HDHomeRunPhysicalTunerConfiguration.IsValidProfile(typedConfiguration.TranscodeProfile))
        {
            errors.Add("TranscodeProfile must be default, heavy, mobile, internet540, internet480, internet360, or internet240.");
        }

        return errors;
    }

    /// <summary>Creates the HDHomeRun physical tuner driver asynchronously.</summary>
    /// <param name="deviceId">Identity of the target device.</param>
    /// <param name="name">Name used by the operation.</param>
    /// <param name="configuration">Configuration to apply.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<IPhysicalTunerDevice> CreateAsync(PhysicalDeviceId deviceId, string name, AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        var connection = await DiscoverAsync(configuration, cancellationToken);

        return new HDHomeRunPhysicalTunerDevice(
            deviceId,
            name,
            connection.DeviceInfo,
            connection.DeviceClient,
            connection.HttpClient,
            connection.Address,
            connection.TranscodeProfile,
            _deviceService,
            _loggerFactory.CreateLogger<HDHomeRunPhysicalTunerDevice>());
    }

    /// <summary>Executes probe asynchronously.</summary>
    /// <param name="configuration">Configuration to apply.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The operation's result.</returns>
    public async ValueTask<PhysicalDeviceProbeResult> ProbeAsync(AdapterConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var connection = await DiscoverAsync(configuration, cancellationToken);
        connection.HttpClient.Dispose();
        var deviceInfo = connection.DeviceInfo;
        return new PhysicalDeviceProbeResult
        {
            SuggestedName = $"{deviceInfo.FriendlyName} ({deviceInfo.DeviceID})",
            Details =
            [
                Detail("Probe_FriendlyName", deviceInfo.FriendlyName),
                Detail("Probe_Model", deviceInfo.ModelNumber),
                Detail("Probe_DeviceId", deviceInfo.DeviceID),
                Detail("Probe_Tuners", deviceInfo.TunerCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Detail("Probe_Firmware", $"{deviceInfo.FirmwareName} {deviceInfo.FirmwareVersion}".Trim()),
                Detail("Probe_BaseUrl", deviceInfo.BaseURL),
                Detail(
                    "Probe_ExtendTranscoding",
                    PluginText.Get(HDHomeRunPhysicalTunerDevice.SupportsTranscoding(deviceInfo) ? "Probe_TranscodingSupported" : "Probe_TranscodingNotSupported"))
            ]
        };
    }

    private async ValueTask<HDHomeRunConnection> DiscoverAsync(AdapterConfiguration configuration, CancellationToken cancellationToken)
    {
        var errors = Validate(configuration);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(configuration));
        }

        var typedConfiguration = configuration.Configuration.Deserialize<HDHomeRunPhysicalTunerConfiguration>(_serializerOptions)
            ?? throw new ArgumentException("Configuration must contain an address.", nameof(configuration));
        _ = TryCreateBaseAddress(typedConfiguration.Address, out var baseAddress);

        var httpClient = _httpClientFactory.CreateClient(HDHomeRunPhysicalTunerServiceCollectionExtensions.HttpClientName);
        try
        {
            httpClient.BaseAddress = baseAddress;
            var deviceClient = new HDHomeRunDeviceClient(_loggerFactory.CreateLogger<HDHomeRunDeviceClient>(), httpClient);
            var deviceInfo = await deviceClient.DiscoverDeviceAsync(cancellationToken);
            if (deviceInfo.TunerCount <= 0)
            {
                throw new InvalidOperationException($"HDHomeRun device '{deviceInfo.DeviceID}' reported invalid tuner count {deviceInfo.TunerCount}.");
            }
            if (typedConfiguration.TranscodeProfile != "default" && !HDHomeRunPhysicalTunerDevice.SupportsTranscoding(deviceInfo))
            {
                throw new InvalidOperationException(
                    $"HDHomeRun model '{deviceInfo.ModelNumber}' does not support EXTEND video profiles. Select Device default or use an HDTC-2US, HDTC-2US-M, or HDTC-2US-L.");
            }

            return new HDHomeRunConnection(baseAddress.DnsSafeHost, httpClient, deviceClient, deviceInfo, typedConfiguration.TranscodeProfile);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    private static PhysicalDeviceProbeDetail Detail(string labelKey, string value) => new() { Label = PluginText.Get(labelKey), Value = value };

    private static bool TryCreateBaseAddress(string? address, out Uri baseAddress)
    {
        baseAddress = null!;
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var candidate = address.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = $"http://{candidate}";
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(parsed.Host)
            || parsed.AbsolutePath != "/"
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        baseAddress = new UriBuilder(parsed) { Path = "/" }.Uri;
        return true;
    }

    private sealed record HDHomeRunConnection(string Address, HttpClient HttpClient, HDHomeRunDeviceClient DeviceClient, HDHomeRunDeviceInfo DeviceInfo, string TranscodeProfile);
}
