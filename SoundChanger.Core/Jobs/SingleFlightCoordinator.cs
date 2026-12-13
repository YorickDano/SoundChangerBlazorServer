using System.Collections.Concurrent;

namespace SoundChanger.Core.Jobs;

/// <summary>
/// Coalesces concurrent asynchronous calls sharing the same key so only one
/// underlying operation executes at a time while preserving per-caller
/// cancellation semantics.
/// </summary>
internal sealed class SingleFlightCoordinator<TKey, TResult>(IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, CoalescedOperation> _inFlight = new(comparer);

    public async Task<TResult> RunAsync(
        TKey key,
        Func<CancellationToken, Task<TResult>> factory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(factory);

        while (true)
        {
            var operation = _inFlight.GetOrAdd(key, _ => new CoalescedOperation(factory));
            if (!operation.TryEnterWaiter())
            {
                _inFlight.TryRemove(KeyValuePair.Create(key, operation));
                continue;
            }

            try
            {
                return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (operation.ExitWaiter())
                {
                    _inFlight.TryRemove(KeyValuePair.Create(key, operation));
                    operation.CancelIfRunning();
                }
                else if (operation.IsCompleted)
                {
                    _inFlight.TryRemove(KeyValuePair.Create(key, operation));
                }
            }
        }
    }

    private sealed class CoalescedOperation
    {
        private readonly Lock _stateLock = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Lazy<Task<TResult>> _task;
        private int _waiters;
        private bool _closed;
        private bool _ctsDisposed;

        public CoalescedOperation(Func<CancellationToken, Task<TResult>> factory) =>
            _task = new Lazy<Task<TResult>>(() =>
            {
                var task = RunOperationAsync(factory);
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return task;
            });

        public bool IsCompleted => _task.IsValueCreated && _task.Value.IsCompleted;

        public bool TryEnterWaiter()
        {
            lock (_stateLock)
            {
                if (_closed)
                {
                    return false;
                }

                _waiters++;
                return true;
            }
        }

        public Task<TResult> WaitAsync(CancellationToken cancellationToken) =>
            _task.Value.WaitAsync(cancellationToken);

        public bool ExitWaiter()
        {
            lock (_stateLock)
            {
                _waiters--;
                if (_waiters == 0)
                {
                    _closed = true;
                    return true;
                }

                return false;
            }
        }

        public void CancelIfRunning()
        {
            var canCancel = false;
            lock (_stateLock)
            {
                if (!_ctsDisposed && (!_task.IsValueCreated || !_task.Value.IsCompleted))
                {
                    canCancel = true;
                }
            }

            if (canCancel)
            {
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task<TResult> RunOperationAsync(Func<CancellationToken, Task<TResult>> factory)
        {
            try
            {
                return await factory(_cts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_stateLock)
                {
                    _ctsDisposed = true;
                    _cts.Dispose();
                }
            }
        }
    }
}
