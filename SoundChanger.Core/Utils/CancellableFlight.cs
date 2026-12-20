using System.Collections.Concurrent;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Waiter-tracked single-flight coordination primitive for cancellable async loads.
/// Multiple concurrent callers for the same key share one execution; if one caller
/// cancels, remaining waiters still receive the result, and if every waiter cancels
/// before completion, the shared <see cref="CancellationTokenSource"/> cancels immediately.
/// </summary>
public sealed class CancellableFlight<T>
{
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _cts = new();
    private Task<T>? _task;
    private int _waiters;
    private bool _completed;
    private bool _cancelled;
    private bool _cancelling;
    private bool _disposed;

    public static async Task<T> RunAsync<TKey>(
        ConcurrentDictionary<TKey, CancellableFlight<T>> inFlight,
        TKey key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(inFlight);
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();

        CancellableFlight<T> flight;
        while (true)
        {
            flight = inFlight.GetOrAdd(key, static _ => new CancellableFlight<T>());
            if (flight.TryAttachWaiter())
            {
                break;
            }

            // A preceding flight just transitioned to zero-waiter cancellation; replace it cleanly.
            inFlight.TryRemove(KeyValuePair.Create(key, flight));
        }

        try
        {
            var task = flight.StartOrGetTask(ct =>
            {
                var running = RunTrackedAsync(inFlight, key, flight, factory, ct);
                ObserveFault(running);
                return running;
            });

            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            flight.ReleaseWaiter(() => inFlight.TryRemove(KeyValuePair.Create(key, flight)));
        }
    }

    public static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static async Task<T> RunTrackedAsync<TKey>(
        ConcurrentDictionary<TKey, CancellableFlight<T>> inFlight,
        TKey key,
        CancellableFlight<T> flight,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken)
        where TKey : notnull
    {
        try
        {
            return await factory(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            inFlight.TryRemove(KeyValuePair.Create(key, flight));
            flight.MarkCompleted();
        }
    }

    private bool TryAttachWaiter()
    {
        lock (_sync)
        {
            if (_cancelled || _disposed)
            {
                return false;
            }

            _waiters++;
            return true;
        }
    }

    private Task<T> StartOrGetTask(Func<CancellationToken, Task<T>> starter)
    {
        lock (_sync)
        {
            return _task ??= starter(_cts.Token);
        }
    }

    private void ReleaseWaiter(Action removeFromRegistry)
    {
        var shouldCancel = false;
        var shouldDispose = false;

        lock (_sync)
        {
            _waiters = Math.Max(0, _waiters - 1);
            if (_waiters == 0)
            {
                if (!_completed && !_cancelled)
                {
                    _cancelled = true;
                    _cancelling = true;
                    shouldCancel = true;
                }
                else if (_completed && !_cancelling && !_disposed)
                {
                    _disposed = true;
                    shouldDispose = true;
                }
            }
        }

        if (shouldCancel)
        {
            removeFromRegistry();
            try
            {
                _cts.Cancel();
            }
            finally
            {
                var disposeAfterCancel = false;
                lock (_sync)
                {
                    _cancelling = false;
                    if (_completed && _waiters == 0 && !_disposed)
                    {
                        _disposed = true;
                        disposeAfterCancel = true;
                    }
                }

                if (disposeAfterCancel)
                {
                    _cts.Dispose();
                }
            }
        }

        if (shouldDispose)
        {
            _cts.Dispose();
        }
    }

    private void MarkCompleted()
    {
        var shouldDispose = false;
        lock (_sync)
        {
            _completed = true;
            if (_waiters == 0 && !_cancelling && !_disposed)
            {
                _disposed = true;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            _cts.Dispose();
        }
    }
}
