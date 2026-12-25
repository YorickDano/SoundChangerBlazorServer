using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Http;
using SoundChanger.Infrastructure.OAuth;

namespace SoundChanger.Tests.Testing.Fakes;

/// <summary>
/// Builds a real <see cref="GoogleAuthorizationCodeFlow"/> backed by an in-memory
/// <see cref="HttpMessageHandler"/> stub so refresh and revoke tests exercise the
/// real Google.Apis.Auth protocol handling without touching the network.
/// </summary>
internal static class StubGoogleAuthFlowFactory
{
    public static GoogleAuthorizationCodeFlow Create(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var handler = new AsyncDelegateHttpMessageHandler(responder);
        return new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = "test-client-id",
                ClientSecret = "test-client-secret"
            },
            Scopes = [YoutubeScopes.ReadOnly],
            DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
            HttpClientFactory = new HttpClientFromMessageHandlerFactory(_ =>
                new HttpClientFromMessageHandlerFactory.ConfiguredHttpMessageHandler(handler, false, false))
        });
    }

    public static GoogleAuthorizationCodeFlow Create(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        Create((req, _) => Task.FromResult(responder(req)));

    private sealed class AsyncDelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
