using Microsoft.Extensions.Localization;

namespace Lineup.App.Web.Services;

/// <summary>Maps the management host's built-in and custom guide publication downloads.</summary>
internal static class GuideOutputEndpoints
{
    private const string GlobalPath = "api/xmltv";
    private const string OutputPath = "api/guide-outputs";

    /// <summary>Describes the browser-facing routes the management host serves for the edited guide output.</summary>
    internal static IReadOnlyList<ApiEndpointDescriptor> Describe(GuideOutputSettingsModel output, IStringLocalizer<UiStrings> text)
    {
        if (!output.Enabled)
        {
            return [];
        }
        if (output.IsBuiltIn)
        {
            return [Document("primary", text["Settings_PrimaryEndpointLabel"], GlobalPath, text["Settings_GlobalXmltvEndpointHelp"])];
        }

        var endpoints = new List<ApiEndpointDescriptor>();
        var key = output.Key.Trim();
        if (GuideOutputKey.IsValid(key))
        {
            endpoints.Add(Document("primary", text["Settings_PrimaryEndpointLabel"], $"{OutputPath}/{key}"));
        }
        endpoints.Add(Document("stable-id", text["Settings_StableIdEndpointLabel"], $"{OutputPath}/{output.Id}", text["Settings_StableIdEndpointHelp"]));
        return endpoints;
    }

    private static ApiEndpointDescriptor Document(string key, string label, string path, string? description = null) => new()
    {
        Key = key,
        Label = label,
        Description = description,
        RelativePath = path,
        Capabilities = ApiEndpointCapabilities.Copy | ApiEndpointCapabilities.Open | ApiEndpointCapabilities.Download,
        OpenQuery = "download=false",
        DownloadQuery = "download=true"
    };

    /// <summary>Registers the existing guide download routes and their publication behavior.</summary>
    internal static void MapGuideOutputEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/" + GlobalPath, async Task<IResult> (
            ITopologyGuideService guides,
            ILineupSettingsService settings,
            IStreamingAdapterRegistry adapters,
            IXmltvPublicationStore publications,
            bool? download,
            CancellationToken cancellationToken) =>
        {
            var output = settings.Settings.Streaming.GuideOutputs.SingleOrDefault(candidate => candidate.IsBuiltIn && candidate.Enabled);
            return output is null
                ? Results.NotFound("The built-in XMLTV guide output is not enabled.")
                : await ServeGuideOutputAsync(output, guides, adapters, publications, download ?? true, cancellationToken);
        })
            .DisableAntiforgery()
            .WithName("GetGlobalXmltvGuideOutput")
            .WithTags("Guide Outputs")
            .WithSummary("Get the global XMLTV guide output")
            .WithDescription("Returns the built-in XMLTV output inline or as a file attachment. The download parameter defaults to true.");

        endpoints.MapGet("/" + OutputPath + "/{guideOutputIdentifier}", async Task<IResult> (
            string guideOutputIdentifier,
            ITopologyGuideService guides,
            ILineupSettingsService settings,
            IStreamingAdapterRegistry adapters,
            IXmltvPublicationStore publications,
            bool? download,
            CancellationToken cancellationToken) =>
        {
            var output = GuideOutputIdentifierResolver.Resolve(
                settings.Settings.Streaming.GuideOutputs,
                guideOutputIdentifier);
            return output is null
                ? Results.NotFound()
                : await ServeGuideOutputAsync(output, guides, adapters, publications, download ?? true, cancellationToken);
        })
            .DisableAntiforgery()
            .WithName("GetGuideOutput")
            .WithTags("Guide Outputs")
            .WithSummary("Get a configured guide output")
            .WithDescription("Returns a guide output selected by its editable key or stable identifier, inline or as a file attachment. The download parameter defaults to true.");
    }

    private static async Task<IResult> ServeGuideOutputAsync(
        GuideOutputDefinition output,
        ITopologyGuideService guides,
        IStreamingAdapterRegistry adapters,
        IXmltvPublicationStore publications,
        bool download,
        CancellationToken cancellationToken
    )
    {
        GuideOutputDestination destination;
        try
        {
            destination = adapters.GetGuideOutput(output.Adapter.Kind).ResolveDestination(output.Adapter);
        }
        catch (InvalidOperationException exception)
        {
            return Results.NotFound(exception.Message);
        }

        if (!publications.Exists(destination.Path))
        {
            var publication = await guides.PublishAsync(output.Id, cancellationToken);
            if (publication is null || !publication.Succeeded)
            {
                return Results.NotFound(publication?.Error ?? "The guide output is not available.");
            }
        }

        var stream = publications.OpenRead(destination.Path);
        if (stream is null)
        {
            return Results.NotFound("The guide output publication is not available.");
        }
        return download
            ? Results.File(stream, destination.ContentType, destination.FileName)
            : Results.File(stream, destination.ContentType);
    }
}
