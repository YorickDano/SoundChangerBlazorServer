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

    public Func<string, object?[]?, object?>? OnInvoke { get; set; }

    public Func<string, CancellationToken, object?[]?, Task<object?>>? OnInvokeAsync { get; set; }

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        lock (_sync)
        {
            _invocations.Add(new JsInvocation(identifier, args));
        }

        if (OnInvokeAsync is not null)
        {
#pragma warning disable BL0016 // Test double implements IJSRuntime directly; internal helper is not browser interop.
            return AwaitResultAsync<TValue>(OnInvokeAsync(identifier, cancellationToken, args));
#pragma warning restore BL0016
        }

        if (OnInvoke is not null && OnInvoke(identifier, args) is TValue result)
        {
            return ValueTask.FromResult(result);
        }

        return ValueTask.FromResult(default(TValue)!);
    }

    private static async ValueTask<TValue> AwaitResultAsync<TValue>(Task<object?> task) =>
        await task is TValue result ? result : default!;
}
