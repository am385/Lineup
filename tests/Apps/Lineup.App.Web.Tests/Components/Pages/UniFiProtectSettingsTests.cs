using System.Text.Json;
using Bunit;
using Lineup.App.Web.Components.Settings;
using Lineup.App.Web.Services;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.Plugin.UniFiProtect;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies Protect-specific Web fields retain adapter settings and never render persisted secrets.</summary>
public sealed class UniFiProtectSettingsTests
{
    /// <summary>Verifies editing and topology serialization retain explicit TLS opt-in and hidden secrets, and clearing removes optional credentials only.</summary>
    [Fact]
    public async Task Edit_SaveReload_PreservesSecretsWithoutRenderingThem()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var configuration = new UniFiProtectConfiguration
        {
            BaseUrl = "https://protect.test",
            ApiKey = "hidden-api-secret",
            TelemetryUsername = "telemetry",
            TelemetryPassword = "hidden-password",
            CertificateAuthorityFile = Path.GetFullPath(Path.Combine("out", "protect-test-ca.pem")),
            MaximumStreams = 3
        };
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault() with
        {
            PhysicalDevices = [new()
            {
                Id = PhysicalDeviceId.New(), Name = "Cameras",
                Adapter = new AdapterConfiguration(UniFiProtectDriver.DriverKind, JsonSerializer.SerializeToElement(configuration))
            }]
        });
        var device = Assert.Single(model.PhysicalDevices);
        var changes = 0;
        var component = context.Render<UniFiProtectSettingsPanel>(parameters => parameters
            .Add(panel => panel.Device, device).Add(panel => panel.Changed, () => changes++));
        Assert.DoesNotContain("hidden-api-secret", component.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-password", component.Markup, StringComparison.Ordinal);
        Assert.False(component.Find(".protect-skip-certificate-validation").HasAttribute("checked"));
        Assert.False(component.Find(".protect-ca-file").HasAttribute("disabled"));

        // Act
        await component.Find(".protect-quality").ChangeAsync(new() { Value = "low" });
        await component.Find(".protect-maximum-streams").ChangeAsync(new() { Value = "6" });
        await component.Find(".protect-major-channel").ChangeAsync(new() { Value = "2000" });
        await component.Find(".protect-api-key").ChangeAsync(new() { Value = "" });
        await component.Find(".protect-telemetry-password").ChangeAsync(new() { Value = "" });
        await component.Find(".protect-skip-certificate-validation").ChangeAsync(new() { Value = true });
        Assert.Empty(editor.TryBuild(model, out var saved));
        var reloaded = UniFiProtectConfiguration.Read(Assert.Single(editor.Edit(saved).PhysicalDevices).AdapterConfiguration);

        // Assert
        Assert.Equal(4, changes);
        Assert.True(reloaded.SkipCertificateValidation);
        Assert.True(component.Find(".protect-ca-file").HasAttribute("disabled"));
        Assert.Equal("low", reloaded.Quality);
        Assert.Equal(6, reloaded.MaximumStreams);
        Assert.Equal(2000, reloaded.StartingChannelNumber);
        Assert.Equal("hidden-api-secret", reloaded.ApiKey);
        Assert.Equal("hidden-password", reloaded.TelemetryPassword);
        Assert.Equal(configuration.CertificateAuthorityFile, reloaded.CertificateAuthorityFile);
        Assert.False(string.IsNullOrEmpty(component.Find(".protect-api-key").GetAttribute("placeholder")));
        Assert.False(string.IsNullOrEmpty(component.Find(".protect-telemetry-password").GetAttribute("placeholder")));
        Assert.DoesNotContain("hidden-password", component.Markup, StringComparison.Ordinal);

        // Act
        await component.Find(".protect-api-key").ChangeAsync(new() { Value = "replacement-key" });
        await component.Find(".protect-clear-telemetry").ClickAsync(new());
        await component.Find(".protect-skip-certificate-validation").ChangeAsync(new() { Value = false });
        var cleared = UniFiProtectConfiguration.Read(device.AdapterConfiguration);

        // Assert
        Assert.Equal("replacement-key", cleared.ApiKey);
        Assert.False(cleared.SkipCertificateValidation);
        Assert.False(component.Find(".protect-ca-file").HasAttribute("disabled"));
        Assert.Equal(configuration.CertificateAuthorityFile, cleared.CertificateAuthorityFile);
        Assert.Null(cleared.TelemetryUsername);
        Assert.Null(cleared.TelemetryPassword);
        Assert.True(string.IsNullOrEmpty(component.Find(".protect-telemetry-password").GetAttribute("placeholder")));
        Assert.DoesNotContain("replacement-key", component.Markup, StringComparison.Ordinal);
    }

    /// <summary>Verifies the requested section and field order within one responsive Protect card.</summary>
    [Fact]
    public async Task Render_GroupsFieldsInRequestedOrder()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var model = CreateModel(JsonSerializer.SerializeToElement(new UniFiProtectConfiguration()));
        var device = Assert.Single(model.PhysicalDevices);
        var text = context.Services.GetRequiredService<IStringLocalizer<UiStrings>>();
        var descriptor = CreateDriver().SettingsDescriptor;
        string FieldId(string key) => $"protect-{device.Id}-{key}";

        // Act
        var component = context.Render<UniFiProtectSettingsPanel>(parameters => parameters.Add(panel => panel.Device, device).Add(panel => panel.SettingsDescriptor, descriptor));
        var sections = component.FindAll("section");

        // Assert
        Assert.Equal(new[] { "Settings_ProtectConnectionHeading", "Settings_ProtectStreamsHeading", "Settings_ProtectLiveViewsHeading", "Settings_ProtectOptionalDataHeading" }
            .Select(key => text[key].Value), sections.Select(section => section.QuerySelector("h6")!.TextContent));
        Assert.Equal(new[] { "baseUrl", "apiKey", "certificateAuthorityFile", "skipCertificateValidation" }.Select(FieldId),
            sections[0].QuerySelectorAll("input, select").Select(field => field.Id));
        Assert.Equal(new[] { "maximumStreams", "quality", "startingChannelNumber", "createRtspsStreamsIfMissing" }.Select(FieldId),
            sections[1].QuerySelectorAll("input, select").Select(field => field.Id));
        Assert.Equal(new[] { "enableLiveViews", "liveViewMajorChannelNumber" }.Select(FieldId),
            sections[2].QuerySelectorAll("input, select").Select(field => field.Id));
        Assert.Equal(new[] { "telemetryUsername", "telemetryPassword" }.Select(FieldId),
            sections[3].QuerySelectorAll("input, select").Select(field => field.Id));
        Assert.Single(sections[3].QuerySelectorAll(".protect-clear-telemetry"));
        Assert.All(sections, section => Assert.Equal(section.QuerySelector("h6")!.Id, section.GetAttribute("aria-labelledby")));
        Assert.Equal(descriptor.Fields.Single(field => field.Key == "certificateAuthorityFile").Description, component.Find($"#{FieldId("caFileHelp")}").TextContent);
        Assert.Equal(descriptor.Fields.Single(field => field.Key == "baseUrl").Label, component.Find($"label[for='{FieldId("baseUrl")}']").TextContent);
        Assert.Equal(FieldId("caFileHelp"), component.Find(".protect-ca-file").GetAttribute("aria-describedby"));
    }

    /// <summary>Verifies old PascalCase and camelCase configurations retain existing values and migrate with both features off.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyConfiguration_EditSaveReload_DefaultsNewFeaturesOff(bool camelCase)
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var legacy = JsonSerializer.SerializeToElement(new
        {
            BaseUrl = "https://protect.test",
            ApiKey = "legacy-api-key",
            CertificateAuthorityFile = Path.GetFullPath(Path.Combine("out", "legacy-ca.pem")),
            SkipCertificateValidation = true,
            MaximumStreams = 7,
            Quality = "medium",
            StartingChannelNumber = 4321,
            TelemetryUsername = "local-user",
            TelemetryPassword = "legacy-password"
        }, new JsonSerializerOptions { PropertyNamingPolicy = camelCase ? JsonNamingPolicy.CamelCase : null });
        var original = UniFiProtectConfiguration.Read(legacy);
        var model = CreateModel(legacy);
        var component = context.Render<UniFiProtectSettingsPanel>(parameters => parameters.Add(panel => panel.Device, Assert.Single(model.PhysicalDevices)));

        // Act
        await component.Find(".protect-quality").ChangeAsync(new() { Value = "low" });
        var editor = new TopologySettingsEditor();
        var errors = editor.TryBuild(model, out var saved);
        var reloaded = UniFiProtectConfiguration.Read(Assert.Single(editor.Edit(saved).PhysicalDevices).AdapterConfiguration);

        // Assert
        Assert.Empty(errors);
        Assert.Equal(original with { Quality = "low" }, reloaded);
        Assert.False(reloaded.CreateRtspsStreamsIfMissing);
        Assert.False(reloaded.EnableLiveViews);
        Assert.Null(reloaded.LiveViewMajorChannelNumber);
        Assert.False(component.Find(".protect-create-rtsps-streams").HasAttribute("checked"));
        Assert.False(component.Find(".protect-enable-live-views").HasAttribute("checked"));
        Assert.True(component.Find(".protect-live-view-major-channel").HasAttribute("disabled"));
        Assert.False(component.Find(".protect-live-view-major-channel").HasAttribute("required"));
        Assert.True(string.IsNullOrEmpty(component.Find(".protect-live-view-major-channel").GetAttribute("value")));
        Assert.DoesNotContain("legacy-api-key", component.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy-password", component.Markup, StringComparison.Ordinal);
    }

    /// <summary>Verifies feature edits round trip without losing a disabled view major, a trusted CA path or hidden secrets.</summary>
    [Fact]
    public async Task LiveViewSettings_SaveReload_RetainsDisabledMajorAndSecrets()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var original = new UniFiProtectConfiguration
        {
            BaseUrl = "https://protect.test",
            ApiKey = "kept-api-secret",
            TelemetryUsername = "local-user",
            TelemetryPassword = "kept-telemetry-secret",
            CertificateAuthorityFile = Path.GetFullPath(Path.Combine("out", "saved-ca.pem"))
        };
        var editor = new TopologySettingsEditor();
        var model = CreateModel(JsonSerializer.SerializeToElement(original));
        var changes = 0;
        var component = context.Render<UniFiProtectSettingsPanel>(parameters => parameters
            .Add(panel => panel.Device, Assert.Single(model.PhysicalDevices)).Add(panel => panel.Changed, () => changes++));

        // Act
        await component.Find(".protect-enable-live-views").ChangeAsync(new() { Value = true });
        await component.Find(".protect-live-view-major-channel").ChangeAsync(new() { Value = "3000" });
        await component.Find(".protect-major-channel").ChangeAsync(new() { Value = "2000" });
        await component.Find(".protect-create-rtsps-streams").ChangeAsync(new() { Value = true });
        await component.Find(".protect-skip-certificate-validation").ChangeAsync(new() { Value = true });
        await component.Find(".protect-api-key").ChangeAsync(new() { Value = "" });
        await component.Find(".protect-telemetry-password").ChangeAsync(new() { Value = "" });
        var enabledErrors = editor.TryBuild(model, out var enabled);
        var enabledSettings = UniFiProtectConfiguration.Read(Assert.Single(editor.Edit(enabled).PhysicalDevices).AdapterConfiguration);

        // Assert
        Assert.Empty(enabledErrors);
        Assert.Equal(5, changes);
        Assert.Equal(original with
        {
            EnableLiveViews = true,
            CreateRtspsStreamsIfMissing = true,
            StartingChannelNumber = 2000,
            LiveViewMajorChannelNumber = 3000,
            SkipCertificateValidation = true
        }, enabledSettings);
        Assert.True(component.Find(".protect-live-view-major-channel").HasAttribute("required"));
        Assert.False(component.Find(".protect-live-view-major-channel").HasAttribute("disabled"));
        Assert.True(component.Find(".protect-ca-file").HasAttribute("disabled"));
        Assert.DoesNotContain("kept-api-secret", component.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("kept-telemetry-secret", component.Markup, StringComparison.Ordinal);

        // Act
        await component.Find(".protect-enable-live-views").ChangeAsync(new() { Value = false });
        await component.Find(".protect-create-rtsps-streams").ChangeAsync(new() { Value = false });
        var disabledErrors = editor.TryBuild(model, out var disabled);
        var reloadedDevice = Assert.Single(editor.Edit(disabled).PhysicalDevices);
        component.Render(parameters => parameters.Add(panel => panel.Device, reloadedDevice));
        var disabledSettings = UniFiProtectConfiguration.Read(reloadedDevice.AdapterConfiguration);

        // Assert
        Assert.Empty(disabledErrors);
        Assert.Equal(7, changes);
        Assert.Equal(enabledSettings with { EnableLiveViews = false, CreateRtspsStreamsIfMissing = false }, disabledSettings);
        Assert.True(component.Find(".protect-live-view-major-channel").HasAttribute("disabled"));
        Assert.False(component.Find(".protect-live-view-major-channel").HasAttribute("required"));
        Assert.Equal("3000", component.Find(".protect-live-view-major-channel").GetAttribute("value"));
        Assert.False(component.Find(".protect-create-rtsps-streams").HasAttribute("checked"));

        // Act
        await component.Find(".protect-enable-live-views").ChangeAsync(new() { Value = true });
        await component.Find(".protect-skip-certificate-validation").ChangeAsync(new() { Value = false });
        var restored = UniFiProtectConfiguration.Read(reloadedDevice.AdapterConfiguration);

        // Assert
        Assert.True(restored.EnableLiveViews);
        Assert.Equal(3000, restored.LiveViewMajorChannelNumber);
        Assert.Equal(original.CertificateAuthorityFile, restored.CertificateAuthorityFile);
        Assert.False(component.Find(".protect-ca-file").HasAttribute("disabled"));
        Assert.False(component.Find(".protect-live-view-major-channel").HasAttribute("disabled"));
    }

    /// <summary>Verifies editor saves delegate conditional view-major validation to the physical driver.</summary>
    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, 1000, true)]
    [InlineData(true, null, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1000000, false)]
    [InlineData(true, 1000, false)]
    [InlineData(true, 2000, true)]
    public async Task LiveViewMajor_Save_UsesConditionalDriverValidation(bool enabled, int? major, bool valid)
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var model = CreateModel(JsonSerializer.SerializeToElement(new UniFiProtectConfiguration
        {
            BaseUrl = "https://protect.test",
            ApiKey = "api-key",
            LiveViewMajorChannelNumber = major
        }));
        var driver = CreateDriver();
        var component = context.Render<UniFiProtectSettingsPanel>(parameters => parameters.Add(panel => panel.Device, Assert.Single(model.PhysicalDevices)));

        // Act
        await component.Find(".protect-enable-live-views").ChangeAsync(new() { Value = enabled });
        var errors = new TopologySettingsEditor().TryBuild(model, out var saved, physicalTunerDrivers: [driver]);
        var settings = UniFiProtectConfiguration.Read(Assert.Single(saved.PhysicalDevices).Adapter.Configuration);

        // Assert
        Assert.Equal(enabled, settings.EnableLiveViews);
        Assert.Equal(major, settings.LiveViewMajorChannelNumber);
        Assert.Equal(valid, errors.Count == 0);
        Assert.Equal(!enabled, component.Find(".protect-live-view-major-channel").HasAttribute("disabled"));
        Assert.Equal(enabled, component.Find(".protect-live-view-major-channel").HasAttribute("required"));
        if (!valid)
        {
            Assert.Contains(errors, error => error.Contains("Live Views require", StringComparison.Ordinal));
        }
    }

    private static UniFiProtectDriver CreateDriver() => new(Path.GetFullPath(Path.Combine("out", "protect-ui-tests")), Substitute.For<IMediaProcessFactory>());

    private static TopologySettingsModel CreateModel(JsonElement configuration) => new TopologySettingsEditor().Edit(TopologySettingsEditor.CreateDefault() with
    {
        PhysicalDevices = [new()
        {
            Id = PhysicalDeviceId.New(),
            Name = "Cameras",
            Adapter = new AdapterConfiguration(UniFiProtectDriver.DriverKind, configuration)
        }]
    });
}
