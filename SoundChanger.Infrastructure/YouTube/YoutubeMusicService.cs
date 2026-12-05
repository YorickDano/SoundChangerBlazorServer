using System.Xml;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Read-only YouTube Music catalogue access. Public endpoints use the API key
/// (and an OAuth token when one is available); liked tracks require OAuth.
/// </summary>
public sealed class YoutubeMusicService : IYoutubeMusicService, IDisposable
{
    private const string MusicCategoryId = "10";
    private static readonly TimeSpan PublicCacheDuration = TimeSpan.FromMinutes(20);

    private readonly YouTubeService _youtubeService;
    private readonly IOAuthService _oauthService;
    private readonly ITokenProvider _tokenProvider;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<YoutubeMusicService> _logger;

    public YoutubeMusicService(
        IOptions<YoutubeApiSettings> youtubeApiSettings,
        IOAuthService oauthService,
        ITokenProvider tokenProvider,
        IMemoryCache cache,
        TimeProvider? timeProvider = null,
        ILogger<YoutubeMusicService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(youtubeApiSettings);

        _youtubeService = new YouTubeService(new BaseClientService.Initializer
        {
            ApiKey = youtubeApiSettings.Value.ApiKey,
            ApplicationName = "YouTubeMusicApp"
        });
        _oauthService = oauthService ?? throw new ArgumentNullException(nameof(oauthService));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<YoutubeMusicService>.Instance;
    }

    public Task AuthorizeAsync() => _oauthService.AuthorizeAsync();

    /// <summary>
    /// The most popular music videos for the current region. This is the same
    /// chart that powers the "Trending" row on YouTube Music.
    /// </summary>
    public async Task<IReadOnlyList<YoutubeTrack>> GetMostPopularTracksAsync(
        int maxResults = 30,
        string? regionCode = null,
        CancellationToken cancellationToken = default)
    {
        var key = $"ytmusic:popular:{maxResults}:{regionCode}";

        var cached = await _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PublicCacheDuration;

            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.Chart = VideosResource.ListRequest.ChartEnum.MostPopular;
            request.VideoCategoryId = MusicCategoryId;
            request.MaxResults = ClampResults(maxResults);
            request.RegionCode = regionCode;
            request.AccessToken = await TryGetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<YoutubeTrack>)ToTracks(response.Items).AsReadOnly();
        }).ConfigureAwait(false);

        return cached ?? [];
    }

    /// <summary>
    /// Fresh music videos ordered by upload date. The Data API does not expose
    /// a dedicated "new releases" feed, so a date-ordered music search is the
    /// closest public equivalent.
    /// </summary>
    public async Task<IReadOnlyList<YoutubeTrack>> GetNewReleasesAsync(
        int maxResults = 24,
        CancellationToken cancellationToken = default)
    {
        var key = $"ytmusic:new:{maxResults}";

        var cached = await _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PublicCacheDuration;

            var request = _youtubeService.Search.List("snippet");
            request.Q = "new music";
            request.Type = "video";
            request.VideoCategoryId = MusicCategoryId;
            request.Order = SearchResource.ListRequest.OrderEnum.Date;
            request.PublishedAfterDateTimeOffset = _timeProvider.GetUtcNow().AddDays(-180);
            request.MaxResults = ClampResults(maxResults);
            request.AccessToken = await TryGetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            var tracks = ToTracks(response.Items);

            var enriched = tracks.Count == 0
                ? tracks
                : await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);

            return (IReadOnlyList<YoutubeTrack>)enriched.AsReadOnly();
        }).ConfigureAwait(false);

        return cached ?? [];
    }

    /// <summary>
    /// Popular videos from a channel. Used to build the "Because you liked..."
    /// rows from the artists that appear most often in the user's likes.
    /// </summary>
    public async Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        var key = $"ytmusic:channel:{channelId}:{maxResults}";

        var cached = await _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PublicCacheDuration;

            var request = _youtubeService.Search.List("snippet");
            request.ChannelId = channelId;
            request.Type = "video";
            request.VideoCategoryId = MusicCategoryId;
            request.Order = SearchResource.ListRequest.OrderEnum.ViewCount;
            request.MaxResults = ClampResults(maxResults);
            request.AccessToken = await TryGetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            var tracks = ToTracks(response.Items);

            var enriched = tracks.Count == 0
                ? tracks
                : await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);

            return (IReadOnlyList<YoutubeTrack>)enriched.AsReadOnly();
        }).ConfigureAwait(false);

        return cached ?? [];
    }

    /// <summary>
    /// Free-text YouTube Music search. Results are enriched with duration and
    /// view counts so the UI can render full rows and cards.
    /// </summary>
    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
        string query,
        int maxResults = 25,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "video";
        request.VideoCategoryId = MusicCategoryId;
        request.MaxResults = ClampResults(maxResults);
        request.PageToken = pageToken;
        request.AccessToken = await TryGetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var tracks = ToTracks(response.Items);

        if (tracks.Count > 0)
        {
            try
            {
                tracks = await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Snippet data is enough to render the row when the optional
                // details call fails (for example because the quota ran out).
                _logger.LogDebug(ex, "Skipping optional metadata enrichment for search query '{Query}'.", query);
            }
        }

        return (tracks, response.NextPageToken);
    }

    /// <summary>
    /// Loads full metadata for known video IDs. Used to fill in duration and
    /// view counts for liked tracks that were cached before those fields were
    /// added to the local database.
    /// </summary>
    public async Task<IReadOnlyList<YoutubeTrack>> GetTracksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var idList = ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var tracks = new List<YoutubeTrack>(idList.Count);
        var accessToken = idList.Count > 0
            ? await TryGetAccessTokenAsync(cancellationToken).ConfigureAwait(false)
            : null;

        foreach (var chunk in idList.Chunk(50))
        {
            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.Id = string.Join(",", chunk);
            request.AccessToken = accessToken;

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            tracks.AddRange(ToTracks(response.Items));
        }

        return tracks;
    }

    /// <summary>
    /// The user's liked music videos. Only videos in the Music category
    /// (category ID "10") are returned — regular liked videos are excluded.
    /// This is the only call that requires a Google OAuth token.
    /// </summary>
    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string? nextPageToken = null,
        int maxResults = 50,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var accessToken = await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.MyRating = VideosResource.ListRequest.MyRatingEnum.Like;
            request.VideoCategoryId = MusicCategoryId;
            request.PageToken = nextPageToken;
            request.MaxResults = ClampResults(maxResults);
            request.AccessToken = accessToken;

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);

            // The Data API does not reliably filter liked videos by category
            // server-side when myRating=like is used, so filter client-side to
            // keep only music-category videos (category ID "10").
            var musicVideos = (response.Items ?? Enumerable.Empty<Video>())
                .Where(video => string.Equals(video.Snippet?.CategoryId, MusicCategoryId, StringComparison.Ordinal))
                .ToList();

            return (ToTracks(musicVideos), response.NextPageToken);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Error getting liked tracks", ex);
        }
    }

    public void Dispose() => _youtubeService.Dispose();

    private async Task<List<YoutubeTrack>> EnrichTracksAsync(
        IReadOnlyList<YoutubeTrack> tracks,
        CancellationToken cancellationToken)
    {
        if (tracks.Count == 0)
        {
            return [];
        }

        var details = await GetTracksByIdsAsync(
            tracks.Select(track => track.Id),
            cancellationToken).ConfigureAwait(false);

        if (details.Count == 0)
        {
            return [.. tracks];
        }

        var byId = details.ToDictionary(track => track.Id, StringComparer.Ordinal);

        return tracks
            .Select(track => byId.TryGetValue(track.Id, out var detail)
                ? track.MergeWith(detail)
                : track)
            .ToList();
    }

    private async Task<string?> TryGetAccessTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Public requests still work with the API key when the user has not
            // connected an account or the stored token can no longer be used.
            _logger.LogDebug(ex, "Proceeding with API key only because no OAuth access token was available.");
            return null;
        }
    }

    private static int ClampResults(int maxResults) => Math.Clamp(maxResults, 1, 50);

    private static List<YoutubeTrack> ToTracks(IEnumerable<Video>? videos) =>
        (videos ?? Enumerable.Empty<Video>())
            .Where(video => !string.IsNullOrWhiteSpace(video.Id))
            .Select(ToTrack)
            .ToList();

    private static List<YoutubeTrack> ToTracks(IEnumerable<SearchResult>? results) =>
        (results ?? Enumerable.Empty<SearchResult>())
            .Where(result => !string.IsNullOrWhiteSpace(result.Id?.VideoId))
            .Select(ToTrack)
            .ToList();

    private static YoutubeTrack ToTrack(Video video)
    {
        var snippet = video.Snippet;

        return new YoutubeTrack
        {
            Id = video.Id,
            Title = snippet?.Title ?? string.Empty,
            ChannelId = snippet?.ChannelId,
            ChannelTitle = snippet?.ChannelTitle ?? string.Empty,
            ThumbnailUrl = BestThumbnail(snippet?.Thumbnails),
            PublishedAt = snippet?.PublishedAtDateTimeOffset?.UtcDateTime,
            CategoryId = snippet?.CategoryId,
            Duration = ParseDuration(video.ContentDetails?.Duration),
            ViewCount = video.Statistics?.ViewCount is { } views ? (long)views : null
        };
    }

    private static YoutubeTrack ToTrack(SearchResult result)
    {
        var snippet = result.Snippet;

        return new YoutubeTrack
        {
            Id = result.Id?.VideoId ?? string.Empty,
            Title = snippet?.Title ?? string.Empty,
            ChannelId = snippet?.ChannelId,
            ChannelTitle = snippet?.ChannelTitle ?? string.Empty,
            ThumbnailUrl = BestThumbnail(snippet?.Thumbnails),
            PublishedAt = snippet?.PublishedAtDateTimeOffset?.UtcDateTime
        };
    }

    private static string? BestThumbnail(ThumbnailDetails? thumbnails) =>
        thumbnails?.Maxres?.Url
        ?? thumbnails?.Standard?.Url
        ?? thumbnails?.High?.Url
        ?? thumbnails?.Medium?.Url
        ?? thumbnails?.Default__?.Url;

    private static TimeSpan? ParseDuration(string? isoDuration)
    {
        if (string.IsNullOrWhiteSpace(isoDuration))
        {
            return null;
        }

        try
        {
            var duration = XmlConvert.ToTimeSpan(isoDuration);
            return duration > TimeSpan.Zero ? duration : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
