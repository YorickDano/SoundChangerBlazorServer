using System.Runtime.CompilerServices;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Shared base for page ViewModels providing disposal-scoped cancellation,
/// busy gating, rate limiting, and consistent error/correlation-ID handling.
/// </summary>
public abstract class PageViewModel : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    protected PageViewModel(
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger logger)
    {
        RateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        UserContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // Cache the token before Dispose so awaiting callers never hit ObjectDisposedException.
        DisposedToken = _cts.Token;
    }

    protected ActionRateLimiter RateLimiter { get; }

    protected IUserContext UserContext { get; }

    protected ILogger Logger { get; }

    protected CancellationToken DisposedToken { get; }

    protected bool IsDisposed => _disposed;

    public bool IsBusy { get; protected set; }

    protected void EnsureAllowed(RateLimitedAction action) =>
        RateLimiter.EnsureAllowed(action, UserContext.Current);

    protected Task<bool> RunAsync(
        Func<CancellationToken, Task> body,
        Action<string?> setError,
        string fallbackMessage,
        RateLimitedAction? rateLimit = null,
        Action? onFinally = null,
        CancellationToken externalToken = default,
        Func<Exception, bool>? handleException = null,
        [CallerMemberName] string operation = "") =>
        RunGuardedAsync(
            isBlocked: () => IsBusy,
            setBusy: busy => IsBusy = busy,
            token: DisposedToken,
            body: body,
            setError: setError,
            fallbackMessage: fallbackMessage,
            rateLimit: rateLimit,
            externalToken: externalToken,
            onFinally: onFinally,
            handleException: handleException,
            operation: operation);

    protected async Task<bool> RunGuardedAsync(
        Func<bool> isBlocked,
        Action<bool> setBusy,
        CancellationToken token,
        Func<CancellationToken, Task> body,
        Action<string?> setError,
        string fallbackMessage,
        RateLimitedAction? rateLimit = null,
        CancellationToken externalToken = default,
        Func<bool>? isCurrent = null,
        Action? onFinally = null,
        Func<Exception, bool>? handleException = null,
        [CallerMemberName] string operation = "")
    {
        ArgumentNullException.ThrowIfNull(isBlocked);
        ArgumentNullException.ThrowIfNull(setBusy);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(setError);

        if (_disposed || isBlocked())
        {
            return false;
        }

        setBusy(true);
        setError(null);

        using var linkedCts = externalToken.CanBeCanceled
            ? (token == DisposedToken
                ? CancellationTokenSource.CreateLinkedTokenSource(DisposedToken, externalToken)
                : CancellationTokenSource.CreateLinkedTokenSource(DisposedToken, token, externalToken))
            : null;
        var effectiveToken = linkedCts?.Token ?? token;

        try
        {
            if (rateLimit is { } action)
            {
                EnsureAllowed(action);
            }

            await body(effectiveToken);
            return true;
        }
        catch (OperationCanceledException) when (externalToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (
            DisposedToken.IsCancellationRequested
            || (isCurrent is not null && !isCurrent())
            || effectiveToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (handleException?.Invoke(ex) == true)
        {
        }
        catch (UserFacingException ex)
        {
            if (ex.InnerException is { } cause)
            {
                Logger.LogWarning("{Operation} rejected audio ({CauseType}).", operation, cause.GetType().Name);
            }

            if (isCurrent is null || isCurrent())
            {
                setError(ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (isCurrent is null || isCurrent())
            {
                setError(UiErrorFormatting.WithCorrelationId(fallbackMessage, out var correlationId));
                Logger.LogWarning(ex, "{Operation} failed (ref: {CorrelationId}).", operation, correlationId);
            }
        }
        finally
        {
            if (isCurrent is null || isCurrent())
            {
                setBusy(false);
            }

            onFinally?.Invoke();
        }

        return false;
    }

    protected bool RunSync(
        Action body,
        Action<string?> setError,
        string fallbackMessage,
        [CallerMemberName] string operation = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(setError);

        if (_disposed || IsBusy)
        {
            return false;
        }

        setError(null);

        try
        {
            body();
            return true;
        }
        catch (UserFacingException ex)
        {
            if (ex.InnerException is { } cause)
            {
                Logger.LogWarning("{Operation} rejected audio ({CauseType}).", operation, cause.GetType().Name);
            }

            setError(ex.Message);
        }
        catch (Exception ex)
        {
            setError(UiErrorFormatting.WithCorrelationId(fallbackMessage, out var correlationId));
            Logger.LogWarning(ex, "{Operation} failed (ref: {CorrelationId}).", operation, correlationId);
        }

        return false;
    }

    protected virtual void OnDisposing()
    {
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        OnDisposing();
        _cts.Cancel();
        _cts.Dispose();
    }
}
