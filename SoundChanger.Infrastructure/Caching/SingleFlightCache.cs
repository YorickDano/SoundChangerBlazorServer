using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Caching.Memory;

namespace SoundChanger.Infrastructure.Caching;

/// <summary>
/// Bounded cache with one shared load per key. Each key must identify a single result
/// type and cancellation policy. Both lookups use the key's own equality semantics.
/// </summary>
public sealed class SingleFlightCache<TKey>(int sizeLimit) : IDisposable where TKey : notnull
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = Math.Max(1, sizeLimit) });
    private readonly ConcurrentDictionary<TKey, CancellableFlight<object>> _inFlight = new();

    internal int InFlightCount => _inFlight.Count;

    /// <summary>
    /// A null entry policy skips storage. The caller can always stop waiting.
    /// Only cancellable loads stop when the last waiter leaves.
    /// </summary>
    public async Task<T> GetOrCreateAsync<T>(
        TKey key,
        Func<CancellationToken, Task<T>> factory,
        Func<T, MemoryCacheEntryOptions?> entryOptions,
        bool cancelWhenAbandoned,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(entryOptions);

        if (TryGet(key, out T? cached))
        {
            return cached;
        }

        return (T)await CancellableFlight<object>.RunAsync(
            _inFlight, key, LoadAsync, cancelWhenAbandoned, cancellationToken).ConfigureAwait(false);

        async Task<object> LoadAsync(CancellableFlight<object> flight)
        {
            // Another flight may have populated the cache between the miss and registration.
            if (TryGet(key, out T? existing))
            {
                return existing;
            }

            var value = await factory(flight.Token).ConfigureAwait(false);
            if (!flight.Token.IsCancellationRequested && entryOptions(value) is { } options)
            {
                flight.PublishIfActive(() => Store(key, value, options));
            }

            return value;
        }
    }

    private bool TryGet<T>(TKey key, [NotNullWhen(true)] out T? value) where T : class
    {
        try
        {
            return _cache.TryGetValue(key, out value) && value is not null;
        }
        catch (ObjectDisposedException)
        {
            value = null;
            return false;
        }
    }

    private void Store(TKey key, object value, MemoryCacheEntryOptions options)
    {
        try
        {
            using var entry = _cache.CreateEntry(key);
            entry.SetOptions(options);
            entry.Size ??= 1;
            entry.Value = value;
        }
        catch (ObjectDisposedException)
        {
            // Shutdown can race with a pending load. Its caller still gets the result.
        }
    }

    public void Dispose() => _cache.Dispose();
}
