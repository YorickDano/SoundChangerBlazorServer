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
/// Read-only YouTube Music catalogue access. Public endpoints use the application
/// API key only (so shared caches are tenant-safe); liked tracks require the
/// authenticated caller's Google OAuth token.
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

    public async Task<IReadOnlyList<YoutubeTrack>> GetMostPopularTracksAsync(
        int maxResults = 30,
        string? regionCode = null,
        CancellationToken cancellationToken = default)
    {
        var key = $"ytmusic:public:popular:{maxResults}:{regionCode}";

        var cached = await _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PublicCacheDuration;

            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.Chart = VideosResource.ListRequest.ChartEnum.MostPopular;
            request.VideoCategoryId = MusicCategoryId;
            request.MaxResults = ClampResults(maxResults);
            request.RegionCode = regionCode;

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<YoutubeTrack>)ToTracks(response.Items).AsReadOnly();
        }).ConfigureAwait(false);

        return cached ?? [];
    }

    public async Task<IReadOnlyList<YoutubeTrack>> GetNewReleasesAsync(
        int maxResults = 24,
        CancellationToken cancellationToken = default)
    {
        var key = $"ytmusic:public:new:{maxResults}";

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

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            var tracks = ToTracks(response.Items);

            var enriched = tracks.Count == 0
                ? tracks
                : await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);

            return (IReadOnlyList<YoutubeTrack>)enriched.AsReadOnly();
        }).ConfigureAwait(false);

        return cached ?? [];
    }

    public async Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        var key = $"ytmusic:public:channel:{channelId}:{maxResults}";

        var cached = await _cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PublicCacheDuration;

            var request = _youtubeService.Search.List("snippet");
            request.ChannelId = channelId;
            request.Type = "video";
            request.VideoCategoryId = MusicCategoryId;
            request.Order = SearchResource.ListRequest.OrderEnum.ViewCount;
            request.MaxResults = ClampResults(maxResults);

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            var tracks = ToTracks(response.Items);

            var enriched = tracks.Count == 0
                ? tracks
                : await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);

            return (IReadOnlyList<YoutubeTrack>)enriched.AsReadOnly();
        }).ConfigureAwait(false);

        return cached ?? [];
    }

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
                _logger.LogDebug(ex, "Skipping optional metadata enrichment for search query '{Query}'.", query);
            }
        }

        return (tracks, response.NextPageToken);
    }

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

        foreach (var chunk in idList.Chunk(50))
        {
            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.Id = string.Join(",", chunk);

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            tracks.AddRange(ToTracks(response.Items));
        }

        return tracks;
    }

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
