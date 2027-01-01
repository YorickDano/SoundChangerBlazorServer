using System.Runtime.CompilerServices;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;
using SoundChanger.Core.Utils;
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

    protected BusyGate Gate { get; } = new();

    protected ActionRateLimiter RateLimiter { get; }

    protected IUserContext UserContext { get; }

    protected ILogger Logger { get; }

    protected CancellationToken DisposedToken { get; }

    protected bool IsDisposed => _disposed;

    public bool IsBusy => Gate.IsBusy;

    public event Action? StateChanged;

    protected void NotifyStateChanged() => StateChanged?.Invoke();

    public virtual void SyncFromLibrary()
    {
    }

    protected virtual void OnBusyChanged(BusyGate gate)
    {
    }

    protected void EnsureAllowed(RateLimitedAction action) =>
        RateLimiter.EnsureAllowed(action, UserContext.Current);

    /// <summary>
    /// Runs an async command guarded by <paramref name="gate"/> (defaulting to <see cref="Gate"/>),
    /// optional rate limiting, disposal-scoped cancellation, and consistent error handling.
    /// </summary>
    /// <param name="token">Default: <see cref="DisposedToken"/>. A custom token must already be linked to <see cref="DisposedToken"/>.</param>
    protected async Task<bool> RunAsync(
        Func<CancellationToken, Task> body,
        Action<string?> setError,
        string fallbackMessage,
        RateLimitedAction? rateLimit = null,
        BusyGate? gate = null,
        CancellationToken token = default,
        [CallerMemberName] string operation = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(setError);

        gate ??= Gate;
        if (IsDisposed || !gate.TryEnter(operation, out var generation))
        {
            return false;
        }

        OnBusyChanged(gate);
        setError(null);
        var ct = token.CanBeCanceled ? token : DisposedToken;
        try
        {
            if (rateLimit is { } action)
            {
                EnsureAllowed(action);
            }

            await body(ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !gate.IsCurrent(generation))
        {
            return false;
        }
        catch (UserFacingException ex) when (gate.IsCurrent(generation))
        {
            if (ex.InnerException is { } cause)
            {
                Logger.LogWarning("{Operation} rejected audio ({CauseType}).", operation, cause.GetType().Name);
            }

            setError(ex.Message);
        }
        catch (Exception ex) when (gate.IsCurrent(generation))
        {
            setError(UiErrorFormatting.WithCorrelationId(fallbackMessage, out var correlationId));
            Logger.LogWarning("{Operation} failed (ref: {CorrelationId}) ({Reason}).", operation, correlationId, LogRedaction.DescribeException(ex));
        }
        catch (Exception)
        {
            // Superseded: stale result, the current operation owns errors.
        }
        finally
        {
            gate.Exit(generation);
            OnBusyChanged(gate);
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
            Logger.LogWarning("{Operation} failed (ref: {CorrelationId}) ({Reason}).", operation, correlationId, LogRedaction.DescribeException(ex));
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
