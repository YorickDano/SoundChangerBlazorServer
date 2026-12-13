using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Read-only YouTube Music catalogue access. Public endpoints use the application
/// API key only (so shared caches are tenant-safe); liked tracks require the
/// authenticated caller's Google OAuth token.
/// </summary>
public sealed class YoutubeMusicService : IYoutubeMusicService
{
    private const string MusicCategoryId = "10";

    private readonly YouTubeService _youtubeService;
    private readonly YoutubeApiOptions _apiOptions;
    private readonly IGoogleAccessTokenProvider _tokenProvider;
    private readonly YoutubeSearchCache _publicCache;
    private readonly ILogger<YoutubeMusicService> _logger;

    public YoutubeMusicService(
        IOptions<YoutubeApiOptions> youtubeApiOptions,
        IGoogleAccessTokenProvider tokenProvider,
        YouTubeService youtubeService,
        YoutubeSearchCache publicCache,
        ILogger<YoutubeMusicService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(youtubeApiOptions);

        _apiOptions = youtubeApiOptions.Value;
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _youtubeService = youtubeService ?? throw new ArgumentNullException(nameof(youtubeService));
        _publicCache = publicCache ?? throw new ArgumentNullException(nameof(publicCache));
        _logger = logger ?? NullLogger<YoutubeMusicService>.Instance;
    }

    public async Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        _apiOptions.RequireApiKey();

        var clampedMaxResults = ClampMaxResults(maxResults);
        var key = YoutubeSearchCache.BuildChannelTracksCacheKey(channelId.Trim(), clampedMaxResults);

        return await _publicCache.GetOrCreateAsync(
            key,
            () => FetchChannelTracksAsync(channelId.Trim(), clampedMaxResults, CancellationToken.None),
            cancellationToken,
            shouldCache: static tracks => tracks.Count > 0).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
        string query,
        int maxResults = 25,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        _apiOptions.RequireApiKey();

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "video";
        request.VideoCategoryId = MusicCategoryId;
        request.MaxResults = ClampMaxResults(maxResults);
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
        _apiOptions.RequireApiKey();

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
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        var accessToken = await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
        request.MyRating = VideosResource.ListRequest.MyRatingEnum.Like;
        request.VideoCategoryId = MusicCategoryId;
        request.PageToken = pageToken;
        request.MaxResults = ClampMaxResults(maxResults);
        request.AccessToken = accessToken;

        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);

        var musicVideos = (response.Items ?? Enumerable.Empty<Video>())
            .Where(video => string.Equals(video.Snippet?.CategoryId, MusicCategoryId, StringComparison.Ordinal))
            .ToList();

        return (ToTracks(musicVideos), response.NextPageToken);
    }

    private async Task<IReadOnlyList<YoutubeTrack>> FetchChannelTracksAsync(
        string channelId,
        int clampedMaxResults,
        CancellationToken cancellationToken)
    {
        var request = _youtubeService.Search.List("snippet");
        request.ChannelId = channelId;
        request.Type = "video";
        request.VideoCategoryId = MusicCategoryId;
        request.Order = SearchResource.ListRequest.OrderEnum.ViewCount;
        request.MaxResults = clampedMaxResults;

        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var tracks = ToTracks(response.Items);
        var enriched = await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);
        return enriched.AsReadOnly();
    }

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

        var byId = new Dictionary<string, YoutubeTrack>(details.Count, StringComparer.Ordinal);
        foreach (var detail in details)
        {
            byId[detail.Id] = detail;
        }

        return tracks
            .Select(track => byId.TryGetValue(track.Id, out var detail)
                ? track.MergeWith(detail)
                : track)
            .ToList();
    }

    private static int ClampMaxResults(int maxResults) => Math.Clamp(maxResults, 1, 50);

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
        var parsedDuration = YoutubeDownloadPolicy.ParseIsoDuration(video.ContentDetails?.Duration);

        return new YoutubeTrack
        {
            Id = video.Id,
            Title = snippet?.Title ?? string.Empty,
            ChannelId = snippet?.ChannelId,
            ChannelTitle = snippet?.ChannelTitle ?? string.Empty,
            ThumbnailUrl = GetBestThumbnailUrl(snippet?.Thumbnails),
            PublishedAtUtc = snippet?.PublishedAtDateTimeOffset?.UtcDateTime,
            CategoryId = snippet?.CategoryId,
            Duration = parsedDuration > TimeSpan.Zero ? parsedDuration : null,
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
            ThumbnailUrl = GetBestThumbnailUrl(snippet?.Thumbnails),
            PublishedAtUtc = snippet?.PublishedAtDateTimeOffset?.UtcDateTime
        };
    }

    private static string? GetBestThumbnailUrl(ThumbnailDetails? thumbnails) =>
        thumbnails?.Maxres?.Url
        ?? thumbnails?.Standard?.Url
        ?? thumbnails?.High?.Url
        ?? thumbnails?.Medium?.Url
        ?? thumbnails?.Default__?.Url;
}
