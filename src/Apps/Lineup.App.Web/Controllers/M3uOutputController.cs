using System.Text;
using Lineup.App.Web.Services;
using Lineup.Plugin.M3U;
using Microsoft.AspNetCore.Mvc;

namespace Lineup.App.Web.Controllers;

/// <summary>Publishes management-hosted standalone M3U playlist outputs and their MPEG-TS streams.</summary>
[ApiController]
[Lineup.Core.VirtualOutputs.Hosting.PluginConnectionEndpoint]
[Route("m3u/{virtualDeviceId:guid}")]
public sealed class M3uOutputController : ControllerBase
{
    private const string StreamLimitError = "The stream or startup limit has been reached.";
    private readonly ILineupSettingsService _settings;
    private readonly IStreamingRouteResolver _routes;
    private readonly IVirtualMpegTsOutputService _streams;
    private readonly IActiveStreamRegistry _activeStreams;
    private readonly ILogger<M3uOutputController> _logger;

    /// <summary>Initializes the management-hosted M3U output controller.</summary>
    public M3uOutputController(
        ILineupSettingsService settings,
        IStreamingRouteResolver routes,
        IVirtualMpegTsOutputService streams,
        IActiveStreamRegistry activeStreams,
        ILogger<M3uOutputController> logger)
    {
        _settings = settings;
        _routes = routes;
        _streams = streams;
        _activeStreams = activeStreams;
        _logger = logger;
    }

    /// <summary>Returns the output's channels as an extended M3U playlist.</summary>
    [HttpGet(M3uOutputPlaylistBuilder.PlaylistPath)]
    public async Task<IActionResult> GetPlaylistAsync(Guid virtualDeviceId, CancellationToken cancellationToken)
    {
        var configuration = Resolve(virtualDeviceId);
        if (configuration is null)
        {
            return NotFound(UnavailableDevice());
        }
        IReadOnlyList<ResolvedVirtualChannel> channels;
        try
        {
            channels = await _routes.GetVirtualLineupAsync(new VirtualDeviceId(virtualDeviceId), cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(UnavailableDevice());
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The M3U output lineup is unavailable." });
        }
        var root = configuration.GetAdvertisedBaseUri() ?? new Uri($"{Request.Scheme}://{Request.Host}{Request.PathBase}/");
        var baseUri = new Uri(root, $"m3u/{virtualDeviceId:D}/");
        Response.Headers.CacheControl = "no-cache";
        return Content(M3uOutputPlaylistBuilder.Build(channels, baseUri, configuration.GetGuideUri()), M3uOutputPlaylistBuilder.PlaylistMediaType, Encoding.UTF8);
    }

    /// <summary>Streams one published channel as MPEG-TS.</summary>
    [HttpGet(M3uOutputPlaylistBuilder.StreamPathPrefix + "{channel}")]
    public async Task<IActionResult> GetStreamAsync(Guid virtualDeviceId, string channel, CancellationToken cancellationToken)
    {
        if (Resolve(virtualDeviceId) is null)
        {
            return NotFound(UnavailableDevice());
        }
        using var startup = _activeStreams.TryBeginStartup(_settings.Settings.MaximumConcurrentStreams, HttpContext.Abort);
        if (startup is null)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = StreamLimitError });
        }
        try
        {
            await using var output = await _streams.OpenAsync(new VirtualDeviceId(virtualDeviceId), channel, cancellationToken);
            var sessionId = StreamSessionId.New().ToString();
            var stream = ActiveStreamPlanFactory.CreateMpegTs(sessionId, channel, DateTime.UtcNow, output.RawSource, output.Source, output.Profile) with
            {
                ClientAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                Flow = output.Flow
            };
            if (!startup.TryRegister(stream, HttpContext.Abort))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, new { error = StreamLimitError });
            }
            startup.Dispose();
            try
            {
                Response.ContentType = M3uOutputPlaylistBuilder.StreamMediaType;
                Response.Headers.CacheControl = "no-cache, no-store";
                await output.Stream.CopyToAsync(Response.Body, cancellationToken);
                return new EmptyResult();
            }
            finally
            {
                _activeStreams.Unregister(sessionId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { error = "The requested channel is unavailable." });
        }
        catch (StreamAcquisitionException exception)
        {
            var mapped = StreamAcquisitionHttpMapper.Map(exception);
            _logger.LogWarning(
                exception,
                "M3U output source acquisition failed for channel {ChannelKey} with code {FailureCode}; retryable: {Retryable}; candidates: {Candidates}",
                channel,
                mapped.Code,
                exception.Retryable,
                StreamAcquisitionHttpMapper.FormatCandidates(exception));
            return StatusCode(mapped.StatusCode, new { error = mapped.Error, code = mapped.Code });
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The requested channel cannot be streamed right now." });
        }
    }

    private M3uOutputConfiguration? Resolve(Guid virtualDeviceId)
    {
        var definition = _settings.Settings.Streaming.VirtualDevices.SingleOrDefault(device =>
            device.Enabled &&
            device.Hosting is null &&
            device.Id.Value == virtualDeviceId &&
            string.Equals(device.Adapter.Kind, M3uVirtualTunerDriver.AdapterKind, StringComparison.OrdinalIgnoreCase));
        return definition is null ? null : M3uOutputConfiguration.Read(definition.Adapter.Configuration);
    }

    private static object UnavailableDevice() => new { error = "The requested M3U output is unavailable." };
}
