using SoundChanger.Core.Options;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Jobs;

/// <summary>
/// Runs an async operation with a linked per-operation timeout, converting
/// timeout-driven cancellations into a caller-specified user-facing exception
/// while letting external caller cancellations propagate normally.
/// </summary>
public static class AsyncTimeout
{
    public static async Task<T> RunAsync<T>(
        TimeSpan timeout,
        Func<CancellationToken, Task<T>> action,
        Func<TimeSpan, Exception> onTimeout,
        CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(onTimeout);

        using var timeoutCts = new CancellationTokenSource(timeout, timeProvider ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            return await action(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw onTimeout(timeout);
        }
    }

    public static Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        AudioLimitsOptions limits,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var (timeout, onTimeout) = kind == AudioJobKind.Download
            ? (limits.DownloadTimeout, (Func<TimeSpan, Exception>)UserFacingException.DownloadTimedOut)
            : (limits.ProcessingTimeout, UserFacingException.ProcessingTimedOut);

        return RunAsync(timeout, action, onTimeout, cancellationToken, timeProvider);
    }
}
