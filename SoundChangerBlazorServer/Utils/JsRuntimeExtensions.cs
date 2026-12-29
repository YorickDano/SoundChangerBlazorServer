using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Safe JS interop wrappers that swallow circuit-teardown exceptions
/// (<see cref="JSDisconnectedException"/>, <see cref="TaskCanceledException"/>,
/// <see cref="ObjectDisposedException"/>) and log/contain <see cref="JSException"/>
/// so rejected browser promises do not terminate the Blazor Server circuit.
/// </summary>
public static class JsRuntimeExtensions
{
    private static ILogger _logger = NullLogger.Instance;

    public static void ConfigureLoggerFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _logger = loggerFactory.CreateLogger(typeof(JsRuntimeExtensions).FullName!);
    }

#pragma warning disable BL0016 // Invocations are executed inside TryCoreAsync's try/catch guard.
    public static ValueTask<IJSObjectReference?> TryImportModuleAsync(
        this IJSRuntime jsRuntime,
        string modulePath) =>
        TryCoreAsync(
            () => jsRuntime.InvokeAsync<IJSObjectReference?>("import", modulePath),
            fallback: null,
            $"import '{modulePath}'");

    public static ValueTask<bool> TryTriggerDownloadAsync(
        this IJSRuntime jsRuntime,
        AudioFile file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var downloadName = $"{AudioFileName.Sanitize(file.Title)}{file.Extension}";
        return jsRuntime.TryInvokeVoidAsync(
            "soundChanger.triggerDownload",
            cancellationToken,
            downloadName,
            file.AudioUrl);
    }

    public static ValueTask<bool> TryInvokeVoidAsync(
        this IJSRuntime jsRuntime,
        string identifier,
        CancellationToken cancellationToken,
        params object?[] args) =>
        TryCoreAsync(
            () => jsRuntime.InvokeVoidAsync(identifier, cancellationToken, args),
            identifier);

    public static ValueTask<bool> TryInvokeVoidAsync(
        this IJSObjectReference? module,
        string identifier,
        params object?[] args) =>
        module is null
            ? ValueTask.FromResult(false)
            : TryCoreAsync(() => module.InvokeVoidAsync(identifier, args), identifier);

    public static ValueTask<T> TryInvokeAsync<T>(
        this IJSRuntime jsRuntime,
        string identifier,
        CancellationToken cancellationToken,
        T fallback,
        params object?[] args) =>
        TryCoreAsync(
            () => jsRuntime.InvokeAsync<T>(identifier, cancellationToken, args),
            fallback,
            identifier);
#pragma warning restore BL0016

    public static async ValueTask TryDisposeAsync(this IJSObjectReference? module)
    {
        if (module is not null)
        {
            _ = await TryCoreAsync(() => module.DisposeAsync(), "module.dispose");
        }
    }

    private static async ValueTask<bool> TryCoreAsync(Func<ValueTask> call, string identifier)
    {
        try
        {
            await call();
            return true;
        }
        catch (Exception ex) when (IsCircuitTeardownException(ex))
        {
            return false;
        }
        catch (JSException ex)
        {
            LogJsException(ex, identifier);
            return false;
        }
    }

    private static async ValueTask<T> TryCoreAsync<T>(Func<ValueTask<T>> call, T fallback, string identifier)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (IsCircuitTeardownException(ex))
        {
            return fallback;
        }
        catch (JSException ex)
        {
            LogJsException(ex, identifier);
            return fallback;
        }
    }

    private static void LogJsException(JSException ex, string operation) =>
        _logger.LogWarning(ex, "JS interop operation '{Operation}' failed.", operation);

    private static bool IsCircuitTeardownException(Exception ex) =>
        ex is JSDisconnectedException
            or TaskCanceledException
            or ObjectDisposedException;
}
