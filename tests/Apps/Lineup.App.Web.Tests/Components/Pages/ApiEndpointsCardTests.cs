using Bunit;
using Lineup.App.Web.Components.Settings;
using Lineup.App.Web.Services;
using Lineup.Core.Common.Streaming;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies the shared API endpoints card renders each endpoint with only its supported actions.</summary>
public sealed class ApiEndpointsCardTests
{
    /// <summary>Verifies endpoint rows expose only their supported actions and copy the plain URL.</summary>
    [Fact]
    public async Task Render_Endpoints_ShowsRowsWithSupportedActionsAndCopiesUrl()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        var copy = context.JSInterop.SetupVoid("copyTextToClipboard", _ => true);
        copy.SetVoidResult();
        ApiEndpoint[] endpoints =
        [
            new() { Key = "device", Label = "Device URL", Description = "Add as a tuner", Url = "http://tv.local:8600/" },
            new()
            {
                Key = "guide", Label = "Primary", Url = "http://tv.local/api/xmltv", OpenUrl = "http://tv.local/api/xmltv?download=false", DownloadUrl = "http://tv.local/api/xmltv?download=true",
                Capabilities = ApiEndpointCapabilities.Open | ApiEndpointCapabilities.Download
            }
        ];
        var component = context.Render<ApiEndpointsCard>(parameters => parameters.Add(card => card.Endpoints, endpoints));

        // Act
        await component.Find("[data-endpoint-key='device'] .api-endpoint-copy").ClickAsync(new());

        // Assert
        var device = component.Find("[data-endpoint-key='device']");
        var guide = component.Find("[data-endpoint-key='guide']");
        Assert.Equal("http://tv.local:8600/", device.QuerySelector(".api-endpoint-url")!.TextContent);
        Assert.Contains("Add as a tuner", device.TextContent, StringComparison.Ordinal);
        Assert.Null(device.QuerySelector(".api-endpoint-open"));
        Assert.Null(device.QuerySelector(".api-endpoint-download"));
        Assert.Null(guide.QuerySelector(".api-endpoint-copy"));
        Assert.Equal("http://tv.local/api/xmltv?download=false", guide.QuerySelector(".api-endpoint-open")!.GetAttribute("href"));
        Assert.Equal("http://tv.local/api/xmltv?download=true", guide.QuerySelector(".api-endpoint-download")!.GetAttribute("href"));
        Assert.Equal("http://tv.local:8600/", Assert.Single(copy.Invocations).Arguments[0]);
        Assert.Empty(component.FindAll(".api-endpoints-unavailable"));
    }

    /// <summary>Verifies an output without usable addresses explains why instead of rendering empty rows.</summary>
    [Fact]
    public async Task Render_NoEndpoints_ShowsUnavailableMessage()
    {
        // Arrange
        await using var context = new LineupWebBunitContext();

        // Act
        var component = context.Render<ApiEndpointsCard>(parameters => parameters.Add(card => card.Endpoints, []));

        // Assert
        Assert.Single(component.FindAll(".api-endpoints-unavailable"));
        Assert.Empty(component.FindAll(".api-endpoint-row"));
    }
}
