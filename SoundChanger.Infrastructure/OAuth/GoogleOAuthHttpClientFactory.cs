using Google.Apis.Http;

namespace SoundChanger.Infrastructure.OAuth;

/// <summary>
/// Bridges ASP.NET Core's <see cref="System.Net.Http.IHttpMessageHandlerFactory"/> to
/// Google.Apis's <see cref="IHttpClientFactory"/> with a bounded request timeout and
/// without disposing pooled handlers.
/// </summary>
public sealed class GoogleOAuthHttpClientFactory(
    IHttpMessageHandlerFactory handlerFactory,
    string clientName,
    TimeSpan timeout) : Google.Apis.Http.IHttpClientFactory
{
    public const string HttpClientName = "GoogleOAuth";

    private readonly HttpClientFromMessageHandlerFactory _inner = new(_ =>
        new HttpClientFromMessageHandlerFactory.ConfiguredHttpMessageHandler(
            (handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory))).CreateHandler(clientName),
            false,
            false));

    public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
    {
        var client = _inner.CreateHttpClient(args);
        client.Timeout = timeout;
        return client;
    }
}
