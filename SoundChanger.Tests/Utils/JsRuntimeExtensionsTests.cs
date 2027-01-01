using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

public class JsRuntimeExtensionsTests
{
    [Fact]
    public async Task TryWrappers_CatchJsExceptionAndReturnFallback()
    {
        var jsRuntime = new ThrowingJsRuntime(() => new JSException("boom"));
        var module = new ThrowingJsModule(() => new JSException("mod boom"));

        Assert.Null(await jsRuntime.TryImportModuleAsync(NullLogger.Instance, "./missing.js"));
        Assert.False(await jsRuntime.TryInvokeVoidAsync(NullLogger.Instance, "fn", CancellationToken.None));
        Assert.False(await module.TryInvokeVoidAsync(NullLogger.Instance, "modFn"));
        Assert.Equal(42, await jsRuntime.TryInvokeAsync(NullLogger.Instance, "getVal", CancellationToken.None, fallback: 42));
        await module.TryDisposeAsync(NullLogger.Instance);
    }

    [Fact]
    public async Task BrowserError_CannotForgeLogLinesOrExposeRawMessage()
    {
        using var logs = new CapturingLoggerFactory();
        var js = new ThrowingJsRuntime(() => new JSException("private-token\r\nforged\u2028entry"));
        Assert.False(await js.TryInvokeVoidAsync(logs.CreateLogger("test"), "fn", CancellationToken.None));

        var entry = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains("JSException", entry.Message);
        Assert.DoesNotContain("private-token", entry.Message);
        Assert.DoesNotContain("forged", entry.Message);
        Assert.False(entry.Message.AsSpan().ContainsAny('\r', '\n', '\u2028'));
    }

    [Fact]
    public async Task TryWrappers_DoNotSwallowInvalidOperationException()
    {
        var jsRuntime = new ThrowingJsRuntime(() => new InvalidOperationException("unexpected bug"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            jsRuntime.TryInvokeVoidAsync(NullLogger.Instance, "fn", CancellationToken.None).AsTask());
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
