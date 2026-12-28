using System.Text;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Core.Utils;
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
        Func<CancellationToken, Task<T>> factory,
        Func<T, TimeSpan?> ttl,
        bool cancelWhenAbandoned,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(ttl);

        if (key.Length > MaxCacheableKeyLength)
        {
            if (cancelWhenAbandoned)
            {
                return await factory(cancellationToken).ConfigureAwait(false);
            }

            var uncached = factory(CancellationToken.None);
            CancellableFlight.ObserveFault(uncached);
            return await uncached.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await _cache.GetOrCreateAsync(
            key,
            factory,
            value => ttl(value) is { Ticks: > 0 } duration
                ? new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = duration }
                : null,
            cancelWhenAbandoned,
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _cache.Dispose();
}
