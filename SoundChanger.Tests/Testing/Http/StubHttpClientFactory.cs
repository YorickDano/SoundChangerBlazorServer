namespace SoundChanger.Tests.Testing.Http;

internal sealed class StubHttpClientFactory : IHttpClientFactory, IDisposable
{
    private readonly HttpClient _client;

    public StubHttpClientFactory(HttpMessageHandler handler, bool disposeHandler = false)
    {
        _client = new HttpClient(handler, disposeHandler);
    }

    public HttpClient CreateClient(string name) => _client;

    public void Dispose() => _client.Dispose();
}
