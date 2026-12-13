namespace SoundChanger.Tests.Testing.Http;

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler, bool disposeHandler = false)
    : IHttpClientFactory, IDisposable
{
    private readonly HttpClient _client = new(handler, disposeHandler);

    public HttpClient CreateClient(string name) => _client;

    public void Dispose() => _client.Dispose();
}
