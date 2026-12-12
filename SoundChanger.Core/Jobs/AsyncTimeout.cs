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
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(onTimeout);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            return await action(timeoutCts.Token).ConfigureAwait(false);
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
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var timeout = kind == AudioJobKind.Download ? limits.DownloadTimeout : limits.ProcessingTimeout;
        Func<TimeSpan, Exception> onTimeout = kind == AudioJobKind.Download
            ? AudioLimitExceededException.DownloadTimedOut
            : AudioLimitExceededException.ProcessingTimedOut;

        return RunAsync(timeout, action, onTimeout, cancellationToken);
    }
}
