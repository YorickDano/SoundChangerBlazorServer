using System.Diagnostics.CodeAnalysis;

namespace SoundChangerBlazorServer.Security;

/// <summary>Acquires all applicable circuit limits together and releases them on circuit disposal.</summary>
public sealed class CircuitLimiter
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _active = new(StringComparer.Ordinal);

    internal int GetActiveCount(string key)
    {
        lock (_sync)
        {
            return _active.GetValueOrDefault(key);
        }
    }

    public bool TryAcquire(IReadOnlyList<(string Key, int Max)> buckets, [NotNullWhen(true)] out IDisposable? lease)
    {
        lock (_sync)
        {
            foreach (var (key, max) in buckets)
            {
                if (_active.GetValueOrDefault(key) >= max)
                {
                    lease = null;
                    return false;
                }
            }

            foreach (var (key, _) in buckets)
            {
                _active[key] = _active.GetValueOrDefault(key) + 1;
            }
        }

        lease = new Lease(this, buckets.Select(b => b.Key).ToArray());
        return true;
    }

    private sealed class Lease(CircuitLimiter owner, string[] keys) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                foreach (var key in keys)
                {
                    if (--owner._active[key] == 0)
                    {
                        owner._active.Remove(key);
                    }
                }
            }
        }
    }
}
