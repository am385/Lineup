using System.Net;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Plugin.M3U.Tests;

/// <summary>Serves canned HTTP responses by absolute URL and records the requests it receives.</summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpResponseMessage>> _responses = new(StringComparer.Ordinal);

    /// <summary>Gets requests in arrival order.</summary>
    internal List<HttpRequestMessage> Requests { get; } = [];

    /// <summary>Registers a response factory for one absolute URL.</summary>
    internal StubHttpHandler On(string url, Func<HttpResponseMessage> response)
    {
        _responses[url] = response;
        return this;
    }

    /// <summary>Registers a successful response with a fixed body.</summary>
    internal StubHttpHandler On(string url, byte[] body, string? contentType = null) => On(url, () =>
    {
        var content = new ByteArrayContent(body);
        if (contentType is not null)
        {
            content.Headers.ContentType = new(contentType);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    });

    /// <summary>Registers a successful playlist response.</summary>
    internal StubHttpHandler OnText(string url, string body) => On(url, System.Text.Encoding.UTF8.GetBytes(body), "audio/x-mpegurl");

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (!_responses.TryGetValue(request.RequestUri!.AbsoluteUri, out var response))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
        var message = response();
        message.RequestMessage = request;
        return Task.FromResult(message);
    }
}

/// <summary>Records media-process launches and fails them without starting a process.</summary>
internal sealed class RejectingProcessFactory : IMediaProcessFactory
{
    /// <summary>Gets every launch request.</summary>
    internal List<MediaProcessRequest> Requests { get; } = [];

    /// <inheritdoc />
    public System.Diagnostics.Process Start(MediaProcessRequest request)
    {
        Requests.Add(request);
        throw new MediaProcessException("The test media process is unavailable.");
    }
}
