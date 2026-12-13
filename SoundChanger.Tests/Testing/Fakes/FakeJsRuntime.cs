using Microsoft.JSInterop;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed record JsInvocation(string Identifier, object?[]? Args);

internal sealed class FakeJsRuntime : IJSRuntime
{
    private readonly List<JsInvocation> _invocations = [];
    private readonly Lock _sync = new();

    public IReadOnlyList<JsInvocation> Invocations
    {
        get
        {
            lock (_sync)
            {
                return _invocations.ToArray();
            }
        }
    }

#pragma warning disable BL0016 // Test double implements IJSRuntime directly; internal calls are not browser interop.
    public int DownloadCalls => CountCalls("soundChanger.triggerDownload");

    public int CountCalls(string identifier)
    {
        lock (_sync)
        {
            return _invocations.Count(i => string.Equals(i.Identifier, identifier, StringComparison.Ordinal));
        }
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);
#pragma warning restore BL0016

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        lock (_sync)
        {
            _invocations.Add(new JsInvocation(identifier, args));
        }

        return ValueTask.FromResult(default(TValue)!);
    }
}
