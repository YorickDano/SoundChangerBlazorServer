using System.Collections.Concurrent;

namespace SoundChanger.Infrastructure.OAuth;

/// <summary>
/// Singleton registry providing per-user <see cref="SemaphoreSlim"/> locks so
/// concurrent OAuth refreshes from multiple tabs of the same user serialize
/// cleanly while different users never block each other.
/// </summary>
public sealed class UserRefreshLockRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public SemaphoreSlim GetLock(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return _locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
    }

    public void Dispose()
    {
        foreach (var (_, semaphore) in _locks)
        {
            semaphore.Dispose();
        }

        _locks.Clear();
    }
}
