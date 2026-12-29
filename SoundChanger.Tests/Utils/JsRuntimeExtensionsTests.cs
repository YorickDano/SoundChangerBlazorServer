using Microsoft.JSInterop;
using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

[TestCategory(TestCategory.Unit)]
public class JsRuntimeExtensionsTests
{
    [Fact]
    public async Task TryWrappers_CatchJsExceptionAndReturnFallback()
    {
        var jsRuntime = new ThrowingJsRuntime(() => new JSException("boom"));
        var module = new ThrowingJsModule(() => new JSException("mod boom"));

        Assert.Null(await jsRuntime.TryImportModuleAsync("./missing.js"));
        Assert.False(await jsRuntime.TryInvokeVoidAsync("fn", CancellationToken.None));
        Assert.False(await module.TryInvokeVoidAsync("modFn"));
        Assert.Equal(42, await jsRuntime.TryInvokeAsync("getVal", CancellationToken.None, fallback: 42));
        await module.TryDisposeAsync();
    }

    [Fact]
    public async Task TryWrappers_DoNotSwallowInvalidOperationException()
    {
        var jsRuntime = new ThrowingJsRuntime(() => new InvalidOperationException("unexpected bug"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            jsRuntime.TryInvokeVoidAsync("fn", CancellationToken.None).AsTask());
    }

    private sealed class ThrowingJsRuntime(Func<Exception> exceptionFactory) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromException<TValue>(exceptionFactory());

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromException<TValue>(exceptionFactory());
    }

    private sealed class ThrowingJsModule(Func<Exception> exceptionFactory) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromException<TValue>(exceptionFactory());

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromException<TValue>(exceptionFactory());

        public ValueTask DisposeAsync() =>
            ValueTask.FromException(exceptionFactory());
    }
}
