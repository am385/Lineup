using System.Text.Json;
using Bunit;
using Lineup.App.Web.Components.Settings;
using Lineup.App.Web.Services;
using Lineup.Core.Common.Streaming;
using Lineup.Plugin.M3U;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies M3U-specific Web fields retain adapter settings and never render the credential-bearing playlist URL.</summary>
public sealed class M3uSettingsTests
{
    /// <summary>Verifies edits round trip through topology serialization while a blank secret field preserves the saved playlist URL.</summary>
    [Fact]
    public async Task Edit_SaveReload_PreservesPlaylistUrlWithoutRenderingIt()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var original = new M3uPhysicalConfiguration { PlaylistUrl = "https://provider.test/get.php?password=hidden-secret", UserAgent = "Player/1" };
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault() with
        {
            PhysicalDevices = [new()
            {
                Id = PhysicalDeviceId.New(), Name = "Provider",
                Adapter = new AdapterConfiguration(M3uPhysicalTunerDriver.DriverKind, JsonSerializer.SerializeToElement(original))
            }]
        });
        var device = Assert.Single(model.PhysicalDevices);
        var changes = 0;
        var component = context.Render<M3uSettingsPanel>(parameters => parameters
            .Add(panel => panel.Device, device).Add(panel => panel.Changed, () => changes++));
        Assert.DoesNotContain("hidden-secret", component.Markup, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(component.Find(".m3u-playlist-url").GetAttribute("placeholder")));

        // Act
        await component.Find(".m3u-playlist-url").ChangeAsync(new() { Value = "" });
        await component.Find(".m3u-user-agent").ChangeAsync(new() { Value = " " });
        await component.Find(".m3u-maximum-streams").ChangeAsync(new() { Value = "5" });
        await component.Find(".m3u-channel-numbering").ChangeAsync(new() { Value = M3uPhysicalConfiguration.SequentialNumbering });
        await component.Find(".m3u-starting-channel").ChangeAsync(new() { Value = "500" });
        await component.Find(".m3u-skip-certificate-validation").ChangeAsync(new() { Value = true });
        var errors = editor.TryBuild(model, out var saved);
        var reloaded = M3uPhysicalConfiguration.Read(Assert.Single(editor.Edit(saved).PhysicalDevices).AdapterConfiguration);

        // Assert
        Assert.Empty(errors);
        Assert.Equal(5, changes);
        Assert.Equal(original with
        {
            UserAgent = null,
            MaximumStreams = 5,
            ChannelNumbering = M3uPhysicalConfiguration.SequentialNumbering,
            StartingChannelNumber = 500,
            SkipCertificateValidation = true
        }, reloaded);
        Assert.DoesNotContain("hidden-secret", component.Markup, StringComparison.Ordinal);

        // Act
        await component.Find(".m3u-playlist-url").ChangeAsync(new() { Value = " https://other.test/list.m3u " });

        // Assert
        Assert.Equal("https://other.test/list.m3u", M3uPhysicalConfiguration.Read(device.AdapterConfiguration).PlaylistUrl);
        Assert.DoesNotContain("other.test", component.Markup, StringComparison.Ordinal);
    }

    /// <summary>Verifies unreadable saved settings render a warning with defaults, and entering a playlist URL replaces them.</summary>
    [Fact]
    public async Task Render_MalformedConfiguration_ShowsWarningAndEditReplacesIt()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault() with
        {
            PhysicalDevices = [new()
            {
                Id = PhysicalDeviceId.New(), Name = "Provider",
                Adapter = new AdapterConfiguration(M3uPhysicalTunerDriver.DriverKind, JsonDocument.Parse("""{"maximumStreams":"many"}""").RootElement.Clone())
            }]
        });
        var device = Assert.Single(model.PhysicalDevices);
        var component = context.Render<M3uSettingsPanel>(parameters => parameters.Add(panel => panel.Device, device));
        Assert.Single(component.FindAll(".m3u-invalid-configuration"));

        // Act
        await component.Find(".m3u-playlist-url").ChangeAsync(new() { Value = "https://other.test/list.m3u" });
        var errors = editor.TryBuild(model, out var saved);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(component.FindAll(".m3u-invalid-configuration"));
        Assert.Equal(
            new M3uPhysicalConfiguration { PlaylistUrl = "https://other.test/list.m3u" },
            M3uPhysicalConfiguration.Read(Assert.Single(saved.PhysicalDevices).Adapter.Configuration));
    }
}
