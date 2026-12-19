using System.Text.Json;
using Bunit;
using Lineup.App.Web.Components.Settings;
using Lineup.App.Web.Services;
using Lineup.Plugin.M3U;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies the M3U output Web fields follow the hosting mode and persist adapter settings.</summary>
public sealed class M3uOutputSettingsTests
{
    /// <summary>Verifies the advertised URL is management-only, guide-output selection uses the advertised root, and settings persist.</summary>
    [Fact]
    public async Task Edit_HostingModesAndGuide_PersistSettings()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var device = editor.AddVirtualDevice(model, new M3uVirtualTunerDriver());
        var changes = 0;
        var component = context.Render<M3uOutputSettingsPanel>(parameters => parameters
            .Add(panel => panel.Device, device)
            .Add(panel => panel.GuideOutputs, model.GuideOutputs)
            .Add(panel => panel.Changed, () => changes++));

        // Act
        await component.Find(".m3u-output-advertised-url").ChangeAsync(new() { Value = " https://tv.example/lineup " });
        await component.Find(".m3u-output-guide-output").ChangeAsync(new() { Value = "https://tv.example/lineup/api/xmltv" });
        var errors = editor.TryBuild(model, out var saved);

        // Assert
        Assert.Empty(errors);
        Assert.Equal(2, changes);
        Assert.Contains(component.FindAll(".m3u-output-guide-output option"), option => option.GetAttribute("value") == "https://tv.example/lineup/api/xmltv");
        var persisted = Assert.Single(saved.VirtualDevices, virtualDevice => virtualDevice.Id == device.Id);
        Assert.Null(persisted.Hosting);
        Assert.Equal(
            new M3uOutputConfiguration { AdvertisedBaseUrl = "https://tv.example/lineup", GuideUrl = "https://tv.example/lineup/api/xmltv" },
            M3uOutputConfiguration.Read(persisted.Adapter.Configuration));

        // Act
        device.UseDedicatedListener = true;
        component.Render();
        await component.Find(".m3u-output-guide-url").ChangeAsync(new() { Value = " " });
        errors = editor.TryBuild(model, out saved);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(component.FindAll(".m3u-output-advertised-url"));
        persisted = Assert.Single(saved.VirtualDevices, virtualDevice => virtualDevice.Id == device.Id);
        Assert.NotNull(persisted.Hosting);
        Assert.Null(M3uOutputConfiguration.Read(persisted.Adapter.Configuration).GuideUrl);
        Assert.Equal(JsonValueKind.Object, persisted.Adapter.Configuration.ValueKind);
    }

    /// <summary>Verifies unreadable saved settings render a warning with defaults, and an edit replaces them with valid settings.</summary>
    [Fact]
    public async Task Render_MalformedConfiguration_ShowsWarningAndEditReplacesIt()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var device = editor.AddVirtualDevice(model, new M3uVirtualTunerDriver());
        device.AdapterConfiguration = JsonDocument.Parse("[]").RootElement.Clone();
        var component = context.Render<M3uOutputSettingsPanel>(parameters => parameters
            .Add(panel => panel.Device, device)
            .Add(panel => panel.GuideOutputs, model.GuideOutputs));
        Assert.Single(component.FindAll(".m3u-output-invalid-configuration"));

        // Act
        await component.Find(".m3u-output-guide-url").ChangeAsync(new() { Value = "https://tv.example/guide.xml" });
        var errors = editor.TryBuild(model, out var saved);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(component.FindAll(".m3u-output-invalid-configuration"));
        var persisted = Assert.Single(saved.VirtualDevices, virtualDevice => virtualDevice.Id == device.Id);
        Assert.Equal(new M3uOutputConfiguration { GuideUrl = "https://tv.example/guide.xml" }, M3uOutputConfiguration.Read(persisted.Adapter.Configuration));
    }
}
