using System.Collections.Concurrent;

namespace SoundChanger.Infrastructure.Caching;

internal static class CancellableFlight
{
    public static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}

/// <summary>
/// Callers share one task per key and can stop waiting independently.
/// When cancellation is disabled, an unwatched task stays joinable until it completes.
/// </summary>
internal sealed class CancellableFlight<T>(bool cancelWhenAbandoned)
{
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource? _cts = cancelWhenAbandoned ? new() : null;
    private Task<T>? _task;
    private int _waiters;
    private bool _completed;
    private bool _cancelled;
    private bool _cancelling;

    public CancellationToken Token => _cts?.Token ?? CancellationToken.None;

    public static Task<T> RunAsync<TKey>(
        ConcurrentDictionary<TKey, CancellableFlight<T>> inFlight,
        TKey key,
        Func<CancellationToken, Task<T>> factory,
        bool cancelWhenAbandoned,
        CancellationToken cancellationToken)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        return RunAsync(inFlight, key, flight => factory(flight.Token), cancelWhenAbandoned, cancellationToken);
    }

    public static async Task<T> RunAsync<TKey>(
        ConcurrentDictionary<TKey, CancellableFlight<T>> inFlight,
        TKey key,
        Func<CancellableFlight<T>, Task<T>> factory,
        bool cancelWhenAbandoned,
        CancellationToken cancellationToken)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(inFlight);
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();

        CancellableFlight<T> flight;
        while (true)
        {
            flight = inFlight.GetOrAdd(key, static (_, cancel) => new CancellableFlight<T>(cancel), cancelWhenAbandoned);
            if (flight.TryAttachWaiter())
            {
                break;
            }

            // A preceding flight just transitioned to zero-waiter cancellation; replace it cleanly.
            inFlight.TryRemove(KeyValuePair.Create(key, flight));
        }

        try
        {
            Task<T> task;
            lock (flight._sync)
            {
                if (flight._task is null)
                {
                    flight._task = RunTrackedAsync(inFlight, key, flight, factory);
                    CancellableFlight.ObserveFault(flight._task);
                }

                task = flight._task;
            }

            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            flight.ReleaseWaiter(() => inFlight.TryRemove(KeyValuePair.Create(key, flight)));
        }
    }

    // The last waiter marks the flight abandoned before removing it and signalling the
    // token. Serialize publication with that decision so a retry cannot be overwritten.
    public void PublishIfActive(Action publish)
    {
        lock (_sync)
        {
            if (!_cancelled)
            {
                publish();
            }
        }
    }

    private static async Task<T> RunTrackedAsync<TKey>(
        ConcurrentDictionary<TKey, CancellableFlight<T>> inFlight,
        TKey key,
        CancellableFlight<T> flight,
        Func<CancellableFlight<T>, Task<T>> factory)
        where TKey : notnull
    {
        try
        {
            return await factory(flight).ConfigureAwait(false);
        }
        finally
        {
            inFlight.TryRemove(KeyValuePair.Create(key, flight));
            flight.MarkCompleted();
        }
    }

    private bool TryAttachWaiter()
    {
        if (_cts is null)
        {
            return true;
        }

        lock (_sync)
        {
            if (_cancelled || _completed)
            {
                return false;
            }

            _waiters++;
            return true;
        }
    }

    private void ReleaseWaiter(Action removeFromRegistry)
    {
        if (_cts is null)
        {
            return;
        }

        lock (_sync)
        {
            if (--_waiters != 0 || _completed)
            {
                return;
            }

            _cancelled = true;
            _cancelling = true;
        }

        removeFromRegistry();
        try
        {
            // Callbacks may complete the factory synchronously. Never run them under the lock.
            _cts.Cancel();
        }
        finally
        {
            lock (_sync)
            {
                _cancelling = false;
                if (_completed)
                {
                    _cts.Dispose();
                }
            }
        }
    }

    private void MarkCompleted()
    {
        if (_cts is null)
        {
            return;
        }

        lock (_sync)
        {
            _completed = true;
            // Whichever finishes last (the factory or Cancel) owns disposal.
            if (!_cancelling)
            {
                _cts.Dispose();
            }
        }
    }
}
