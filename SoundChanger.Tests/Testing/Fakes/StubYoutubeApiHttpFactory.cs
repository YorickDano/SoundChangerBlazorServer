using System.Net;
using System.Text;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;

namespace SoundChanger.Tests.Testing.Fakes;

/// <summary>
/// Lightweight HTTP stub for unit testing <see cref="YouTubeService"/> clients without network I/O.
/// </summary>
internal static class StubYoutubeApiHttpFactory
{
    public static YouTubeService CreateService(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        CreateService((request, _) => Task.FromResult(responder(request)));

    public static YouTubeService CreateService(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
        new(new BaseClientService.Initializer
        {
            ApiKey = "test-api-key",
            ApplicationName = "SoundChanger.Tests",
            HttpClientFactory = new SingleHandlerFactory(new DelegatingStubHandler(responder))
        });

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class DelegatingStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : Google.Apis.Http.IHttpClientFactory
    {
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args) =>
            new(new ConfigurableMessageHandler(handler));
    }
}
