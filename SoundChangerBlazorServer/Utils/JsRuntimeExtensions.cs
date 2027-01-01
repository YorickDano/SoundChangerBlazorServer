using Microsoft.Extensions.Logging;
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
#pragma warning disable BL0016 // Invocations are executed inside TryCoreAsync's try/catch guard.
    public static ValueTask<IJSObjectReference?> TryImportModuleAsync(
        this IJSRuntime jsRuntime,
        ILogger logger,
        string modulePath) =>
        TryCoreAsync(
            logger,
            () => jsRuntime.InvokeAsync<IJSObjectReference?>("import", modulePath),
            fallback: null,
            "import");

    public static ValueTask<bool> TryTriggerDownloadAsync(
        this IJSRuntime jsRuntime,
        ILogger logger,
        AudioFile file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var downloadName = $"{AudioFileName.Sanitize(file.Title)}{file.Extension}";
        return jsRuntime.TryInvokeVoidAsync(
            logger,
            "soundChanger.triggerDownload",
            cancellationToken,
            downloadName,
            file.AudioUrl);
    }

    public static ValueTask<bool> TryInvokeVoidAsync(
        this IJSRuntime jsRuntime,
        ILogger logger,
        string identifier,
        CancellationToken cancellationToken,
        params object?[] args) =>
        TryCoreAsync(
            logger,
            () => jsRuntime.InvokeVoidAsync(identifier, cancellationToken, args),
            identifier);

    public static ValueTask<bool> TryInvokeVoidAsync(
        this IJSObjectReference? module,
        ILogger logger,
        string identifier,
        params object?[] args) =>
        module is null
            ? ValueTask.FromResult(false)
            : TryCoreAsync(logger, () => module.InvokeVoidAsync(identifier, args), identifier);

    public static ValueTask<T> TryInvokeAsync<T>(
        this IJSRuntime jsRuntime,
        ILogger logger,
        string identifier,
        CancellationToken cancellationToken,
        T fallback,
        params object?[] args) =>
        TryCoreAsync(
            logger,
            () => jsRuntime.InvokeAsync<T>(identifier, cancellationToken, args),
            fallback,
            identifier);
#pragma warning restore BL0016

    public static async ValueTask TryDisposeAsync(this IJSObjectReference? module, ILogger logger)
    {
        if (module is not null)
        {
            _ = await TryCoreAsync(logger, () => module.DisposeAsync(), "module.dispose");
        }
    }

    private static async ValueTask<bool> TryCoreAsync(ILogger logger, Func<ValueTask> call, string identifier)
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
            LogJsException(logger, ex, identifier);
            return false;
        }
    }

    private static async ValueTask<T> TryCoreAsync<T>(ILogger logger, Func<ValueTask<T>> call, T fallback, string identifier)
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
            LogJsException(logger, ex, identifier);
            return fallback;
        }
    }

    private static void LogJsException(ILogger logger, JSException ex, string operation) =>
        logger.LogWarning("JS interop operation '{Operation}' failed ({Reason}).",
            operation, LogRedaction.DescribeException(ex));

    private static bool IsCircuitTeardownException(Exception ex) =>
        ex is JSDisconnectedException
            or TaskCanceledException
            or ObjectDisposedException;
}
