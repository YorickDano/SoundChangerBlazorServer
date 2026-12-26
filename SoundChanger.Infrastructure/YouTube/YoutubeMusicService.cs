using System.Net;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Read-only YouTube Music catalogue access. Public endpoints use the application
/// API key only (so shared caches are tenant-safe); liked tracks require the
/// authenticated caller's Google OAuth token.
/// </summary>
public sealed class YoutubeMusicService : IYoutubeMusicService
{
    private const string MusicCategoryId = "10";
    private const int MinLikedTracksPerCall = 12;
    private const int MaxLikedPagesPerCall = 4; // <= 4 quota units per call

    private readonly YouTubeService _youtubeService;
    private readonly YoutubeApiOptions _apiOptions;
    private readonly GoogleAccessTokenProvider _tokenProvider;
    private readonly IOAuthTokenStore _tokenStore;
    private readonly YoutubeSearchCache _publicCache;
    private readonly YoutubeQuotaBudget _quotaBudget;
    private readonly ILogger<YoutubeMusicService> _logger;

    public YoutubeMusicService(
        IOptions<YoutubeApiOptions> youtubeApiOptions,
        GoogleAccessTokenProvider tokenProvider,
        IOAuthTokenStore tokenStore,
        YouTubeService youtubeService,
        YoutubeSearchCache publicCache,
        YoutubeQuotaBudget quotaBudget,
        ILogger<YoutubeMusicService> logger)
    {
        ArgumentNullException.ThrowIfNull(youtubeApiOptions);

        _apiOptions = youtubeApiOptions.Value;
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _youtubeService = youtubeService ?? throw new ArgumentNullException(nameof(youtubeService));
        _publicCache = publicCache ?? throw new ArgumentNullException(nameof(publicCache));
        _quotaBudget = quotaBudget ?? throw new ArgumentNullException(nameof(quotaBudget));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        _apiOptions.RequireApiKey();

        var trimmedChannelId = channelId.Trim();
        var clampedMaxResults = ClampMaxResults(maxResults);
        var key = YoutubeSearchCache.BuildChannelTracksCacheKey(trimmedChannelId, clampedMaxResults);

        return await _publicCache.GetOrCreateAsync(
            key,
            () => FetchChannelTracksAsync(trimmedChannelId, clampedMaxResults, CancellationToken.None),
            cancellationToken,
            getCacheDuration: tracks => tracks.Count > 0
                ? _publicCache.DefaultCacheDuration
                : _publicCache.EmptyCacheDuration).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
        string query,
        int maxResults = 25,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        _apiOptions.RequireApiKey();

        var trimmedQuery = query.Trim();
        YoutubeApiOptions.EnsureValidSearchQueryLength(trimmedQuery);

        var clampedMaxResults = ClampMaxResults(maxResults);
        var key = YoutubeSearchCache.BuildMusicSearchCacheKey(trimmedQuery, clampedMaxResults, pageToken);

        var page = await _publicCache.GetOrCreateAsync(
            key,
            () => ExecuteSearchTracksAsync(trimmedQuery, clampedMaxResults, pageToken, CancellationToken.None),
            cancellationToken,
            getCacheDuration: result => result.Tracks.Count > 0 && !result.Degraded
                ? _publicCache.DefaultCacheDuration
                : _publicCache.EmptyCacheDuration).ConfigureAwait(false);

        return (page.Tracks, page.NextPageToken);
    }

    private async Task<CachedSearchPage> ExecuteSearchTracksAsync(
        string query,
        int clampedMaxResults,
        string? pageToken,
        CancellationToken cancellationToken)
    {
        _quotaBudget.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "video";
        request.VideoCategoryId = MusicCategoryId;
        request.MaxResults = clampedMaxResults;
        request.PageToken = pageToken;

        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
            .ConfigureAwait(false);
        var tracks = ToTracks(response.Items);
        var degraded = false;

        if (tracks.Count > 0)
        {
            try
            {
                tracks = await EnrichTracksAsync(tracks, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                degraded = true;
                _logger.LogWarning(ex, "Skipping optional metadata enrichment for search query (length {QueryLength}).", query.Length);
            }
        }

        return new CachedSearchPage(tracks.AsReadOnly(), response.NextPageToken, degraded);
    }

    private async Task<IReadOnlyList<YoutubeTrack>> GetTracksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        _apiOptions.RequireApiKey();

        var idList = ids
            .Where(YoutubeIds.IsValidVideoId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var tracks = new List<YoutubeTrack>(idList.Count);

        foreach (var chunk in idList.Chunk(50))
        {
            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.Id = string.Join(",", chunk);

            var response = await request
                .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
                .ConfigureAwait(false);
            tracks.AddRange(ToTracks(response.Items));
        }

        return tracks;
    }

    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string userId,
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var accessToken = await _tokenProvider.GetAccessTokenAsync(userId, cancellationToken).ConfigureAwait(false);
        var credential = GoogleCredential.FromAccessToken(accessToken);
        var clampedMaxResults = ClampMaxResults(maxResults);
        var targetMusicCount = Math.Min(MinLikedTracksPerCall, clampedMaxResults);
        var musicVideos = new List<Video>();
        var token = pageToken;
        var pages = 0;

        do
        {
            var request = _youtubeService.Videos.List("snippet,contentDetails,statistics");
            request.MyRating = VideosResource.ListRequest.MyRatingEnum.Like;
            request.PageToken = token;
            request.MaxResults = clampedMaxResults;
            request.Credential = credential;

            VideoListResponse response;
            try
            {
                response = await request
                    .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (YoutubeReauthorizationRequiredException)
            {
                await _tokenStore.ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
                throw;
            }

            musicVideos.AddRange((response.Items ?? Enumerable.Empty<Video>())
                .Where(video => string.Equals(video.Snippet?.CategoryId, MusicCategoryId, StringComparison.Ordinal)));

            var nextToken = string.IsNullOrWhiteSpace(response.NextPageToken) ? null : response.NextPageToken;
            token = string.Equals(nextToken, token, StringComparison.Ordinal) ? null : nextToken;
        }
        while (musicVideos.Count < targetMusicCount && token is not null && ++pages < MaxLikedPagesPerCall);

        return (ToTracks(musicVideos), token);
    }

    internal static bool TryGetUploadsPlaylistId(string channelId, out string uploadsPlaylistId)
    {
        if (!string.IsNullOrWhiteSpace(channelId)
            && channelId.Length > 2
            && channelId.StartsWith("UC", StringComparison.Ordinal))
        {
            uploadsPlaylistId = "UU" + channelId[2..];
            return true;
        }

        uploadsPlaylistId = string.Empty;
        return false;
    }

    internal static IReadOnlyList<YoutubeTrack> SelectTopMusicTracks(
        IEnumerable<YoutubeTrack> tracks,
        int maxResults) =>
        tracks
            .Where(track => string.Equals(track.CategoryId, MusicCategoryId, StringComparison.Ordinal))
            .OrderByDescending(static track => track.ViewCount ?? 0)
            .ThenByDescending(static track => track.PublishedAtUtc ?? DateTime.MinValue)
            .Take(ClampMaxResults(maxResults))
            .ToList()
            .AsReadOnly();

    private async Task<IReadOnlyList<YoutubeTrack>> FetchChannelTracksAsync(
        string channelId,
        int clampedMaxResults,
        CancellationToken cancellationToken)
    {
        if (!TryGetUploadsPlaylistId(channelId, out var uploadsPlaylistId))
        {
            return Array.Empty<YoutubeTrack>();
        }

        // Using the channel's uploads playlist (playlistItems.list = 1 unit) plus
        // videos.list (1 unit) costs 2 quota units instead of search.list (101 units).
        var playlistRequest = _youtubeService.PlaylistItems.List("contentDetails");
        playlistRequest.PlaylistId = uploadsPlaylistId;
        playlistRequest.MaxResults = 50;

        PlaylistItemListResponse response;
        try
        {
            response = await playlistRequest
                .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return Array.Empty<YoutubeTrack>();
        }

        var videoIds = (response.Items ?? Enumerable.Empty<PlaylistItem>())
            .Select(static item => item.ContentDetails?.VideoId)
            .Where(YoutubeIds.IsValidVideoId)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (videoIds.Count == 0)
        {
            return Array.Empty<YoutubeTrack>();
        }

        var details = await GetTracksByIdsAsync(videoIds, cancellationToken).ConfigureAwait(false);
        return SelectTopMusicTracks(details, clampedMaxResults);
    }

    private sealed record CachedSearchPage(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken, bool Degraded);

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
            .Where(video => YoutubeIds.IsValidVideoId(video.Id))
            .Select(ToTrack)
            .ToList();

    private static List<YoutubeTrack> ToTracks(IEnumerable<SearchResult>? results) =>
        (results ?? Enumerable.Empty<SearchResult>())
            .Where(result => YoutubeIds.IsValidVideoId(result.Id?.VideoId))
            .Select(ToTrack)
            .ToList();

    internal static YoutubeTrack ToTrack(Video video)
    {
        var snippet = video.Snippet;
        var parsedDuration = YoutubeDurationParser.ParseIsoDuration(video.ContentDetails?.Duration);

        return new YoutubeTrack
        {
            Id = video.Id,
            Title = snippet?.Title ?? string.Empty,
            ChannelId = snippet?.ChannelId,
            ChannelTitle = snippet?.ChannelTitle ?? string.Empty,
            ThumbnailUrl = GetThumbnailUrl(snippet?.Thumbnails),
            LargeThumbnailUrl = GetLargeThumbnailUrl(snippet?.Thumbnails),
            PublishedAtUtc = snippet?.PublishedAtDateTimeOffset?.UtcDateTime,
            CategoryId = snippet?.CategoryId,
            Duration = parsedDuration > TimeSpan.Zero ? parsedDuration : null,
            ViewCount = video.Statistics?.ViewCount is { } views ? (long)views : null
        };
    }

    internal static YoutubeTrack ToTrack(SearchResult result)
    {
        var snippet = result.Snippet;

        return new YoutubeTrack
        {
            Id = result.Id?.VideoId ?? string.Empty,
            Title = snippet?.Title ?? string.Empty,
            ChannelId = snippet?.ChannelId,
            ChannelTitle = snippet?.ChannelTitle ?? string.Empty,
            ThumbnailUrl = GetThumbnailUrl(snippet?.Thumbnails),
            LargeThumbnailUrl = GetLargeThumbnailUrl(snippet?.Thumbnails),
            PublishedAtUtc = snippet?.PublishedAtDateTimeOffset?.UtcDateTime
        };
    }

    // 16:9 without letterboxing (~15 KB). High (480x360) and Standard (640x480) are 4:3 with black bars.
    private static string? GetThumbnailUrl(ThumbnailDetails? thumbnails) =>
        thumbnails?.Medium?.Url
        ?? thumbnails?.High?.Url
        ?? thumbnails?.Default__?.Url;

    private static string? GetLargeThumbnailUrl(ThumbnailDetails? thumbnails) =>
        thumbnails?.Maxres?.Url
        ?? thumbnails?.Standard?.Url
        ?? GetThumbnailUrl(thumbnails);
}
