using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Infrastructure.Caching;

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

    private readonly SingleFlightCache<string> _cache;

    public YoutubeSearchCache(
        int sizeLimit = DefaultSizeLimit,
        TimeSpan? duration = null,
        TimeSpan? emptyDuration = null)
    {
        _cache = new SingleFlightCache<string>(sizeLimit);
        DefaultCacheDuration = duration ?? DefaultDuration;
        EmptyCacheDuration = emptyDuration ?? DefaultEmptyDuration;
    }

    public TimeSpan DefaultCacheDuration { get; }

    public TimeSpan EmptyCacheDuration { get; }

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

    public static string BuildSearchCacheKey(YoutubeSearchScope scope, string? pageToken, string query) =>
        $"yt:public:search:{(scope == YoutubeSearchScope.Music ? "music" : "video")}:{pageToken ?? string.Empty}:{NormalizeSearchQuery(query)}";

    public static string BuildVideoByIdCacheKey(string videoId) =>
        "yt:public:video:id:" + videoId;

    public static string BuildPlaylistByIdCacheKey(string playlistId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);
        return "yt:public:playlist:id:" + playlistId;
    }

    public static string BuildPlaylistQueryCacheKey(string query) =>
        "yt:public:playlist:q:" + NormalizeSearchQuery(query);

    public static string BuildChannelTracksCacheKey(string channelId, int clampedMaxResults) =>
        $"yt:public:channel:{channelId}:{clampedMaxResults}";

    public Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        Func<T, TimeSpan?> ttl,
        bool cancelWhenAbandoned,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(ttl);

        Debug.Assert(
            key.Length <= MaxCacheableKeyLength,
            $"Cache key length {key.Length} exceeded {MaxCacheableKeyLength}; callers must validate query length before caching.");

        return _cache.GetOrCreateAsync(
            key,
            factory,
            value => ttl(value) is { Ticks: > 0 } duration
                ? new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = duration }
                : null,
            cancelWhenAbandoned,
            cancellationToken);
    }

    public void Dispose() => _cache.Dispose();
}
