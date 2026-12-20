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

    public static async ValueTask<IJSObjectReference?> TryImportModuleAsync(
        this IJSRuntime jsRuntime,
        string modulePath)
    {
        try
        {
            return await jsRuntime.InvokeAsync<IJSObjectReference>("import", modulePath);
        }
        catch (Exception ex) when (IsCircuitTeardownException(ex))
        {
            return null;
        }
        catch (JSException ex)
        {
            LogJsException(ex, $"import '{modulePath}'");
            return null;
        }
    }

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

    public static async ValueTask<bool> TryInvokeVoidAsync(
        this IJSRuntime jsRuntime,
        string identifier,
        CancellationToken cancellationToken,
        params object?[] args)
    {
        try
        {
            await jsRuntime.InvokeVoidAsync(identifier, cancellationToken, args);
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

    public static async ValueTask<bool> TryInvokeVoidAsync(
        this IJSRuntime jsRuntime,
        string identifier,
        params object?[] args)
    {
        try
        {
            await jsRuntime.InvokeVoidAsync(identifier, args);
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

    public static async ValueTask<bool> TryInvokeVoidAsync(
        this IJSObjectReference? module,
        string identifier,
        params object?[] args)
    {
        if (module is null)
        {
            return false;
        }

        try
        {
            await module.InvokeVoidAsync(identifier, args);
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

    public static async ValueTask<T> TryInvokeAsync<T>(
        this IJSRuntime jsRuntime,
        string identifier,
        CancellationToken cancellationToken,
        T fallback,
        params object?[] args)
    {
        try
        {
            return await jsRuntime.InvokeAsync<T>(identifier, cancellationToken, args);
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

    public static async ValueTask<T> TryInvokeAsync<T>(
        this IJSObjectReference? module,
        string identifier,
        T fallback,
        params object?[] args)
    {
        if (module is null)
        {
            return fallback;
        }

        try
        {
            return await module.InvokeAsync<T>(identifier, args);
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

    public static async ValueTask TryDisposeAsync(this IJSObjectReference? module)
    {
        if (module is null)
        {
            return;
        }

        try
        {
            await module.DisposeAsync();
        }
        catch (Exception ex) when (IsCircuitTeardownException(ex))
        {
        }
        catch (JSException ex)
        {
            LogJsException(ex, "module.dispose");
        }
    }

    private static void LogJsException(JSException ex, string operation) =>
        _logger.LogWarning(ex, "JS interop operation '{Operation}' failed.", operation);

    private static bool IsCircuitTeardownException(Exception ex) =>
        ex is JSDisconnectedException
            or TaskCanceledException
            or ObjectDisposedException;
}
