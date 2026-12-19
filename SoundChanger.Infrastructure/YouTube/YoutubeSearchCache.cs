using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Core.Utils;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Bounded, stampede-coalescing memory cache for public (API-key-only) YouTube
/// lookups. Key prefixes must remain type-disjoint because in-flight tasks share
/// one dictionary. Never stores per-user OAuth data.
/// </summary>
public sealed class YoutubeSearchCache : IDisposable
{
    public const int DefaultSizeLimit = 512;
    public const int MaxCacheableKeyLength = 256;
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultEmptyDuration = TimeSpan.FromMinutes(5);

    private readonly MemoryCache _cache;
    private readonly TimeSpan _duration;
    private readonly TimeSpan _emptyDuration;
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellableFlight> _cancellableInFlight = new(StringComparer.Ordinal);

    public YoutubeSearchCache(
        int sizeLimit = DefaultSizeLimit,
        TimeSpan? duration = null,
        TimeSpan? emptyDuration = null)
    {
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = Math.Max(1, sizeLimit)
        });
        _duration = duration ?? DefaultDuration;
        _emptyDuration = emptyDuration ?? DefaultEmptyDuration;
    }

    public TimeSpan DefaultCacheDuration => _duration;

    public TimeSpan EmptyCacheDuration => _emptyDuration;

    /// <summary>
    /// Normalizes a free-text search query by trimming, collapsing repeated
    /// whitespace into single spaces, and lowercasing.
    /// </summary>
    public static string NormalizeSearchQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(trimmed.Length);
        var previousWasWhitespace = false;

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasWhitespace)
                {
                    builder.Append(' ');
                    previousWasWhitespace = true;
                }
            }
            else
            {
                builder.Append(char.ToLowerInvariant(ch));
                previousWasWhitespace = false;
            }
        }

        return builder.ToString();
    }

    public static string BuildPlaylistByIdCacheKey(string playlistId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);
        return "yt:search:playlist:id:" + playlistId;
    }

    /// <summary>
    /// Resolves a cache key for a playlist lookup. Extracted playlist IDs keep their
    /// original casing (YouTube IDs are case-sensitive); free-text queries are normalized.
    /// </summary>
    public static (string Key, string? PlaylistId) ResolvePlaylistCacheKey(string query)
    {
        if (YoutubeIds.TryParsePlaylistId(query, out var playlistId))
        {
            return (BuildPlaylistByIdCacheKey(playlistId), playlistId);
        }

        return ("yt:search:playlist:q:" + NormalizeSearchQuery(query), null);
    }

    public static string BuildVideoSearchCacheKey(string query) =>
        "yt:search:video:" + NormalizeSearchQuery(query);

    public static string BuildVideoByIdCacheKey(string videoId) =>
        "yt:public:video:id:" + videoId;

    public static string BuildMusicSearchCacheKey(string query, int clampedMaxResults, string? pageToken) =>
        $"yt:public:music-search:{clampedMaxResults}:{pageToken ?? string.Empty}:{NormalizeSearchQuery(query)}";

    public static string BuildChannelTracksCacheKey(string channelId, int clampedMaxResults) =>
        $"yt:public:channel:{channelId}:{clampedMaxResults}";

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<Task<T>> factory,
        CancellationToken cancellationToken = default,
        Func<T, bool>? shouldCache = null,
        Func<T, TimeSpan?>? getCacheDuration = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (key.Length > MaxCacheableKeyLength)
        {
            var uncached = factory();
            ObserveFault(uncached);
            return await uncached.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            return cached;
        }

        Lazy<Task<object>>? created = null;
        created = new Lazy<Task<object>>(() =>
        {
            var task = LoadAndCacheAsync(key, created!, factory, shouldCache, getCacheDuration);
            ObserveFault(task);
            return task;
        });

        var load = _inFlight.GetOrAdd(key, created);
        var result = await load.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        return (T)result;
    }

    /// <summary>
    /// Coalesces concurrent requests like <see cref="GetOrCreateAsync{T}"/> while tracking
    /// active waiters: if every caller cancels before the load completes, the shared
    /// <see cref="CancellationToken"/> passed to <paramref name="factory"/> is cancelled immediately.
    /// </summary>
    public async Task<T> GetOrCreateCancellableAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default,
        Func<T, bool>? shouldCache = null,
        Func<T, TimeSpan?>? getCacheDuration = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (key.Length > MaxCacheableKeyLength)
        {
            return await factory(cancellationToken).ConfigureAwait(false);
        }

        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            return cached;
        }

        CancellableFlight flight;
        while (true)
        {
            flight = _cancellableInFlight.GetOrAdd(key, static _ => new CancellableFlight());
            if (flight.TryAttachWaiter())
            {
                break;
            }

            // A preceding flight just transitioned to zero-waiter cancellation; replace it cleanly.
            _cancellableInFlight.TryRemove(KeyValuePair.Create(key, flight));
        }

        try
        {
            var task = flight.StartOrGetTask(ct =>
            {
                var running = LoadAndCacheCancellableAsync(key, flight, factory, shouldCache, getCacheDuration, ct);
                ObserveFault(running);
                return running;
            });

            var result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return (T)result;
        }
        finally
        {
            flight.ReleaseWaiter(() => _cancellableInFlight.TryRemove(KeyValuePair.Create(key, flight)));
        }
    }

    public void Dispose() => _cache.Dispose();

    private async Task<object> LoadAndCacheCancellableAsync<T>(
        string key,
        CancellableFlight flight,
        Func<CancellationToken, Task<T>> factory,
        Func<T, bool>? shouldCache,
        Func<T, TimeSpan?>? getCacheDuration,
        CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            if (_cache.TryGetValue(key, out T? cached) && cached is not null)
            {
                return cached;
            }

            var value = await factory(cancellationToken).ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                StoreIfCacheable(key, value, shouldCache, getCacheDuration);
            }

            return value;
        }
        finally
        {
            _cancellableInFlight.TryRemove(KeyValuePair.Create(key, flight));
            flight.MarkCompleted();
        }
    }

    private sealed class CancellableFlight
    {
        private readonly Lock _sync = new();
        private readonly CancellationTokenSource _cts = new();
        private Task<object>? _task;
        private int _waiters;
        private bool _completed;
        private bool _cancelled;
        private bool _cancelling;
        private bool _disposed;

        public bool TryAttachWaiter()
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

        public Task<object> StartOrGetTask(Func<CancellationToken, Task<object>> starter)
        {
            lock (_sync)
            {
                return _task ??= starter(_cts.Token);
            }
        }

        public void ReleaseWaiter(Action removeFromRegistry)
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

        public void MarkCompleted()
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

    private async Task<object> LoadAndCacheAsync<T>(
        string key,
        Lazy<Task<object>> entry,
        Func<Task<T>> factory,
        Func<T, bool>? shouldCache,
        Func<T, TimeSpan?>? getCacheDuration)
        where T : class
    {
        try
        {
            // Re-check once inside the single-flight load in case a preceding flight just populated the cache.
            if (_cache.TryGetValue(key, out T? cached) && cached is not null)
            {
                return cached;
            }

            var value = await factory().ConfigureAwait(false);
            StoreIfCacheable(key, value, shouldCache, getCacheDuration);
            return value;
        }
        finally
        {
            _inFlight.TryRemove(KeyValuePair.Create(key, entry));
        }
    }

    private void StoreIfCacheable<T>(
        string key,
        T value,
        Func<T, bool>? shouldCache,
        Func<T, TimeSpan?>? getCacheDuration)
        where T : class
    {
        TimeSpan? ttl = getCacheDuration is not null
            ? getCacheDuration(value)
            : (shouldCache is null || shouldCache(value) ? _duration : null);

        if (ttl is { Ticks: > 0 } effectiveTtl)
        {
            _cache.Set(key, value, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = effectiveTtl,
                Size = 1
            });
        }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
