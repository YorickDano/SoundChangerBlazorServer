using System.Collections.Concurrent;

namespace SoundChanger.Tests.Testing.Http;

internal sealed record RecordedHttpRequest(HttpMethod Method, Uri? RequestUri, string? Body);

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage>? _responder;
    private readonly ConcurrentQueue<HttpResponseMessage> _queuedResponses = new();
    private readonly List<RecordedHttpRequest> _recorded = [];
    private readonly Lock _sync = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    public StubHttpMessageHandler(params HttpResponseMessage[] responses)
    {
        foreach (var response in responses)
        {
            _queuedResponses.Enqueue(response);
        }
    }

    public HttpRequestMessage? LastRequest { get; private set; }

    public string? LastRequestBody { get; private set; }

    public IReadOnlyList<RecordedHttpRequest> RecordedRequests
    {
        get
        {
            lock (_sync)
            {
                return _recorded.ToArray();
            }
        }
    }

    public StubHttpMessageHandler Enqueue(HttpResponseMessage response)
    {
        _queuedResponses.Enqueue(response);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);

        lock (_sync)
        {
            LastRequest = request;
            LastRequestBody = body;
            _recorded.Add(new RecordedHttpRequest(request.Method, request.RequestUri, body));
        }

        if (_queuedResponses.TryDequeue(out var queued))
        {
            return queued;
        }

        if (_responder is not null)
        {
            return _responder(request);
        }

        throw new InvalidOperationException(
            $"No HTTP response configured for {request.Method} {request.RequestUri}.");
    }
}
