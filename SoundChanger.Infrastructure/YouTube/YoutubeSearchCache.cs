using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Core.Utils;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Bounded, stampede-coalescing memory cache for public (API-key-only) YouTube
/// video and playlist lookups. Never stores per-user OAuth data.
/// </summary>
public sealed class YoutubeSearchCache : IDisposable
{
    public const int DefaultSizeLimit = 512;
    public const int MaxCacheableKeyLength = 200;
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(30);

    private readonly MemoryCache _cache;
    private readonly TimeSpan _duration;
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _inFlight = new(StringComparer.Ordinal);

    public YoutubeSearchCache(
        int sizeLimit = DefaultSizeLimit,
        TimeSpan? duration = null)
    {
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = Math.Max(1, sizeLimit)
        });
        _duration = duration ?? DefaultDuration;
    }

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

    public static string BuildPlaylistByIdCacheKey(string playlistId) =>
        "yt:search:playlist:id:" + playlistId;

    /// <summary>
    /// Builds a cache key for a playlist lookup. Extracted playlist IDs keep their
    /// original casing (YouTube IDs are case-sensitive); free-text queries are normalized.
    /// </summary>
    public static (string Key, string? PlaylistId) BuildPlaylistCacheKey(string query)
    {
        var playlistId = YoutubeUrlParser.ExtractPlaylistId(query);
        if (!string.IsNullOrEmpty(playlistId))
        {
            return (BuildPlaylistByIdCacheKey(playlistId), playlistId);
        }

        return ("yt:search:playlist:q:" + NormalizeSearchQuery(query), null);
    }

    public static string BuildVideoSearchCacheKey(string query) =>
        "yt:search:video:" + NormalizeSearchQuery(query);

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<Task<T>> factory,
        CancellationToken cancellationToken = default,
        Func<T, bool>? shouldCache = null)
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

        var load = GetOrCreateInFlight(key, factory, shouldCache);
        if (load.IsValueCreated && load.Value.IsCompleted && !load.Value.IsCompletedSuccessfully)
        {
            _inFlight.TryRemove(KeyValuePair.Create(key, load));
            load = GetOrCreateInFlight(key, factory, shouldCache);
        }

        var result = await load.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        return (T)result;
    }

    public void Dispose() => _cache.Dispose();

    private Lazy<Task<object>> GetOrCreateInFlight<T>(
        string key,
        Func<Task<T>> factory,
        Func<T, bool>? shouldCache)
        where T : class
    {
        Lazy<Task<object>>? created = null;
        created = new Lazy<Task<object>>(() =>
        {
            var task = LoadAndCacheAsync(key, created!, factory, shouldCache);
            ObserveFault(task);
            return task;
        });

        return _inFlight.GetOrAdd(key, created);
    }

    private async Task<object> LoadAndCacheAsync<T>(
        string key,
        Lazy<Task<object>> entry,
        Func<Task<T>> factory,
        Func<T, bool>? shouldCache)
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
            if (shouldCache is null || shouldCache(value))
            {
                _cache.Set(key, value, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = _duration,
                    Size = 1
                });
            }

            return value;
        }
        finally
        {
            _inFlight.TryRemove(KeyValuePair.Create(key, entry));
        }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
