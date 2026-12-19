using System.Text.Json;
using Bunit;
using Lineup.App.Web.Components.Settings;
using Lineup.App.Web.Services;
using Lineup.Core.Common.Guides;
using Lineup.Core.Common.Streaming;
using Lineup.Plugin.M3U;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies M3U guide-source Web fields edit adapter settings without rendering the credential-bearing guide URL.</summary>
public sealed class M3uGuideSourceSettingsTests
{
    /// <summary>Verifies a blank secret field preserves the saved guide URL, toggles persist, and the playlist-guide button clears the override.</summary>
    [Fact]
    public async Task Edit_SecretAndToggles_PersistWithoutRenderingGuideUrl()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var original = new M3uGuideConfiguration { GuideUrl = "https://provider.test/xmltv.php?password=hidden-secret" };
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault() with
        {
            GuideSources = [new GuideSourceDefinition
            {
                Id = GuideSourceId.New(),
                Name = "Provider guide",
                Adapter = new AdapterConfiguration(M3uGuideSourceDriver.DriverKind, JsonSerializer.SerializeToElement(original))
            }]
        });
        var source = Assert.Single(model.GuideSources);
        var changes = 0;
        var component = context.Render<M3uGuideSourceSettingsPanel>(parameters => parameters
            .Add(panel => panel.Source, source).Add(panel => panel.Changed, () => changes++));
        Assert.DoesNotContain("hidden-secret", component.Markup, StringComparison.Ordinal);

        // Act
        await component.Find(".m3u-guide-url").ChangeAsync(new() { Value = " " });
        await component.Find(".m3u-guide-user-agent").ChangeAsync(new() { Value = "Guide/1" });
        await component.Find(".m3u-guide-import-all").ChangeAsync(new() { Value = true });
        await component.Find(".m3u-guide-skip-certificate-validation").ChangeAsync(new() { Value = true });
        var errors = editor.TryBuild(model, out var saved);
        var reloaded = M3uGuideConfiguration.Read(Assert.Single(editor.Edit(saved).GuideSources).AdapterConfiguration);

        // Assert
        Assert.Empty(errors);
        Assert.Equal(3, changes);
        Assert.Equal(original with { UserAgent = "Guide/1", ImportAllChannels = true, SkipCertificateValidation = true }, reloaded);
        Assert.DoesNotContain("hidden-secret", component.Markup, StringComparison.Ordinal);

        // Act
        await component.Find(".m3u-guide-clear-url").ClickAsync(new());

        // Assert
        Assert.Null(M3uGuideConfiguration.Read(source.AdapterConfiguration).GuideUrl);
        Assert.Empty(component.FindAll(".m3u-guide-clear-url"));
        Assert.Equal(4, changes);
    }

    /// <summary>Verifies unreadable saved settings render a warning with defaults, and an edit replaces them with valid settings.</summary>
    [Fact]
    public async Task Render_MalformedConfiguration_ShowsWarningAndEditReplacesIt()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault() with
        {
            GuideSources = [new GuideSourceDefinition
            {
                Id = GuideSourceId.New(),
                Name = "Provider guide",
                Adapter = new AdapterConfiguration(M3uGuideSourceDriver.DriverKind, JsonDocument.Parse("""{"guideUrl":5}""").RootElement.Clone())
            }]
        });
        var source = Assert.Single(model.GuideSources);
        var component = context.Render<M3uGuideSourceSettingsPanel>(parameters => parameters.Add(panel => panel.Source, source));
        Assert.Single(component.FindAll(".m3u-guide-invalid-configuration"));

        // Act
        await component.Find(".m3u-guide-user-agent").ChangeAsync(new() { Value = "Guide/1" });
        var errors = editor.TryBuild(model, out var saved);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(component.FindAll(".m3u-guide-invalid-configuration"));
        Assert.Equal(new M3uGuideConfiguration { UserAgent = "Guide/1" }, M3uGuideConfiguration.Read(Assert.Single(saved.GuideSources).Adapter.Configuration));
    }
}
