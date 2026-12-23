namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Per-key concurrency limiter that waits for a permit rather than rejecting,
/// and removes idle entries as soon as no callers remain for a key.
/// </summary>
internal sealed class KeyedConcurrencyGate(int permitsPerKey)
{
    private readonly int _permitsPerKey = permitsPerKey > 0
        ? permitsPerKey
        : throw new ArgumentOutOfRangeException(nameof(permitsPerKey));

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<T> RunAsync<T>(string key, Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                _entries[key] = entry = new Entry(_permitsPerKey);
            }

            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await body(ct).ConfigureAwait(false);
            }
            finally
            {
                entry.Semaphore.Release();
            }
        }
        finally
        {
            lock (_entries)
            {
                if (--entry.Users == 0)
                {
                    _entries.Remove(key);
                    entry.Semaphore.Dispose();
                }
            }
        }
    }

    internal int TrackedKeyCount
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    private sealed class Entry(int permits)
    {
        public readonly SemaphoreSlim Semaphore = new(permits, permits);
        public int Users;
    }
}
