using System.Text;
using Lineup.Core.VirtualOutputs.Hosting;
using Lineup.Core.VirtualOutputs.Protocol;
using Lineup.Plugin.M3U;

var bootstrap = await VirtualOutputWorkerBootstrapReader.ReadAsync(cancellationToken: CancellationToken.None);
if (!string.Equals(bootstrap.VirtualDevice.Adapter.Kind, M3uVirtualTunerDriver.AdapterKind, StringComparison.Ordinal))
{
    throw new InvalidOperationException($"M3U output worker cannot host adapter kind '{bootstrap.VirtualDevice.Adapter.Kind}'.");
}

var guideUri = M3uOutputConfiguration.Read(bootstrap.VirtualDevice.Adapter.Configuration).GetGuideUri();
var hosting = bootstrap.VirtualDevice.Hosting
    ?? throw new InvalidDataException("M3U output worker requires dedicated hosting configuration.");
var bindingsByPort = VirtualOutputBindingResolver.CreatePortMap(hosting);
var listenerPolicy = new VirtualOutputListenerPolicy(bootstrap);
var session = new VirtualOutputWorkerSession(bootstrap);
await session.RegisterAsync();
var admission = new PluginConnectionAdmission(session);
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    options.UseUtcTimestamp = true;
});
listenerPolicy.AddServices(builder.Services);
builder.WebHost.ConfigureKestrel(admission.Configure);
builder.WebHost.ConfigureKestrel(listenerPolicy.Configure);

var app = builder.Build();
listenerPolicy.UseForwardedHeaders(app);
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (!listenerPolicy.Allows(context))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(context);
});

admission.Use(app, app.Logger, countUnmarkedEndpoints: true,
    writeFailure: (context, _, message) => context.Response.WriteAsJsonAsync(new M3uWorkerError { Error = message }, context.RequestAborted));
var sessionContext = session.Context!;

app.MapGet("/" + M3uOutputPlaylistBuilder.PlaylistPath, async (HttpContext context, CancellationToken cancellationToken) =>
{
    try
    {
        var lineup = await session.Broker.GetLineupAsync(new VirtualOutputLineupRequest { Session = sessionContext }, cancellationToken);
        var baseUri = VirtualOutputBindingResolver.ResolvePublicBaseUri(bindingsByPort, context.Connection.LocalPort);
        context.Response.Headers.CacheControl = "no-cache";
        return Results.Text(M3uOutputPlaylistBuilder.Build(lineup.Channels, baseUri, guideUri), M3uOutputPlaylistBuilder.PlaylistMediaType, Encoding.UTF8);
    }
    catch (VirtualOutputClientException exception)
    {
        return Results.Json(new M3uWorkerError { Error = exception.Message }, statusCode: GetFailureStatusCode(exception.FailureCode));
    }
});
app.MapGet("/" + M3uOutputPlaylistBuilder.StreamPathPrefix + "{channel}", async (HttpContext context, string channel, CancellationToken cancellationToken) =>
{
    try
    {
        await using var output = await session.Broker.OpenStreamAsync(new VirtualOutputOpenStreamRequest
        {
            Session = sessionContext,
            RequestId = VirtualOutputStreamRequestId.New(),
            ChannelKey = channel,
            Client = new VirtualOutputClientContext
            {
                Address = context.Connection.RemoteIpAddress?.ToString(),
                UserAgent = context.Request.Headers.UserAgent.ToString()
            }
        }, cancellationToken);
        context.Response.ContentType = output.Response.ContentType ?? M3uOutputPlaylistBuilder.StreamMediaType;
        context.Response.Headers.CacheControl = "no-cache, no-store";
        await output.Stream.CopyToAsync(context.Response.Body, cancellationToken);
        return Results.Empty;
    }
    catch (VirtualOutputClientException exception)
    {
        return Results.Json(new M3uWorkerError { Error = exception.Message }, statusCode: GetFailureStatusCode(exception.FailureCode));
    }
});

await app.StartAsync();
await session.Broker.ReportHealthAsync(new VirtualOutputWorkerHealthReport
{
    Session = sessionContext,
    Ready = true,
    Bindings = hosting.Bindings.Select(binding => binding.PublicBaseUri).ToArray()
});
using var leaseCancellation = new CancellationTokenSource();
var leaseLoop = session.RunLeaseLoopAsync(
    () => (true, admission.ActiveConnections),
    app.Lifetime.StopApplication,
    leaseCancellation.Token);
await app.WaitForShutdownAsync();
leaseCancellation.Cancel();
try
{
    await leaseLoop;
}
catch (OperationCanceledException) when (leaseCancellation.IsCancellationRequested)
{
}
await app.DisposeAsync();

static int GetFailureStatusCode(VirtualOutputFailureCode failureCode) =>
    failureCode switch
    {
        VirtualOutputFailureCode.ChannelNotFound => StatusCodes.Status404NotFound,
        VirtualOutputFailureCode.ResourceLimit => StatusCodes.Status429TooManyRequests,
        VirtualOutputFailureCode.CapabilityDenied => StatusCodes.Status403Forbidden,
        VirtualOutputFailureCode.InvalidRequest => StatusCodes.Status400BadRequest,
        VirtualOutputFailureCode.SourceNotFound => StatusCodes.Status404NotFound,
        VirtualOutputFailureCode.SourceInvalid => StatusCodes.Status400BadRequest,
        VirtualOutputFailureCode.SourceError => StatusCodes.Status502BadGateway,
        VirtualOutputFailureCode.ProtectedContent => StatusCodes.Status422UnprocessableEntity,
        _ => StatusCodes.Status503ServiceUnavailable
    };

/// <summary>Describes an HTTP error returned by the isolated M3U output worker.</summary>
public sealed record M3uWorkerError
{
    /// <summary>Gets the safe client-facing error.</summary>
    public required string Error { get; init; }
}
