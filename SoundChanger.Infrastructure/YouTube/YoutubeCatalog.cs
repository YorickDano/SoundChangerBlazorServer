using System.Net;
using System.Text.Json;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Unified YouTube Data API v3 catalog. Public lookups use the server API key only
/// (tenant-safe shared cache); liked tracks use the caller's OAuth token and are never cached.
/// Personalized Mix playlists (<c>RD...</c>) fall back to <c>yt-dlp</c> because Data API does not serve them.
/// </summary>
public sealed class YoutubeCatalog : IYoutubeCatalog
{
    private const string MusicCategoryId = "10";
    private const int VideoSearchPageSize = 10;
    private const int MusicSearchPageSize = 25;
    private const int PlaylistPageSize = 50;
    private const int MinLikedTracksPerCall = 12;
    private const int MaxLikedPagesPerCall = 4; // <= 4 quota units per call

    private static readonly JsonSerializerOptions MixJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly YouTubeService _youtubeService;
    private readonly YoutubeApiOptions _apiOptions;
    private readonly YoutubeSearchCache _publicCache;
    private readonly YoutubeQuotaBudget _quotaBudget;
    private readonly AudioLimitsOptions _limits;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly GoogleAccessTokenProvider _tokenProvider;
    private readonly IYtDlpRunner _ytDlp;
    private readonly ILogger<YoutubeCatalog> _logger;

    public YoutubeCatalog(
        IOptions<YoutubeApiOptions> youtubeApiOptions,
        YouTubeService youtubeService,
        YoutubeSearchCache publicCache,
        YoutubeQuotaBudget quotaBudget,
        AudioLimitsOptions limits,
        AudioJobScheduler jobScheduler,
        IYtDlpRunner ytDlp,
        GoogleAccessTokenProvider tokenProvider,
        ILogger<YoutubeCatalog> logger)
    {
        ArgumentNullException.ThrowIfNull(youtubeApiOptions);

        _apiOptions = youtubeApiOptions.Value;
        _youtubeService = youtubeService ?? throw new ArgumentNullException(nameof(youtubeService));
        _publicCache = publicCache ?? throw new ArgumentNullException(nameof(publicCache));
        _quotaBudget = quotaBudget ?? throw new ArgumentNullException(nameof(quotaBudget));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        _ytDlp = ytDlp ?? throw new ArgumentNullException(nameof(ytDlp));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<YoutubeTrack?> GetVideoAsync(string videoId, CancellationToken ct = default)
    {
        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        EnsureConfigured();

        var key = YoutubeSearchCache.BuildVideoByIdCacheKey(videoId);
        var lookup = await _publicCache.GetOrCreateAsync(
            key,
            innerCt => FetchVideoByIdAsync(videoId, innerCt),
            result => Ttl(result.Track is { IsLiveOrUpcoming: false }),
            cancelWhenAbandoned: false,
            ct).ConfigureAwait(false);

        return lookup.Track;
    }

    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchAsync(
        string queryOrUrl,
        YoutubeSearchScope scope,
        string? pageToken = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryOrUrl);
        EnsureConfigured();

        var trimmedQuery = queryOrUrl.Trim();

        // Direct YouTube video URLs resolve via videos.list (1 unit) instead of search.list (100 units).
        if (string.IsNullOrEmpty(pageToken) && YoutubeIds.TryParseVideoId(trimmedQuery, out var directVideoId))
        {
            var track = await GetVideoAsync(directVideoId, ct).ConfigureAwait(false);
            return (track is not null ? [track] : [], null);
        }

        YoutubeApiOptions.EnsureValidSearchQueryLength(trimmedQuery);

        var key = YoutubeSearchCache.BuildSearchCacheKey(scope, pageToken, trimmedQuery);
        var page = await _publicCache.GetOrCreateAsync(
            key,
            innerCt => ExecuteSearchAsync(trimmedQuery, scope, pageToken, innerCt),
            result => Ttl(result.Tracks.Count > 0 && !result.Degraded),
            cancelWhenAbandoned: false,
            ct).ConfigureAwait(false);

        return (page.Tracks, page.NextPageToken);
    }

    public async Task<IReadOnlyList<YoutubeTrack>> GetPlaylistTracksAsync(
        string playlistUrlOrQuery,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistUrlOrQuery);

        var trimmed = playlistUrlOrQuery.Trim();
        if (!YoutubeIds.TryParsePlaylistId(trimmed, out var playlistId))
        {
            EnsureConfigured();
            YoutubeApiOptions.EnsureValidSearchQueryLength(trimmed);

            // Cache both hits (30 min) and misses (5 min) under the free-text query key so
            // repeated empty playlist searches do not repeatedly burn 100 search.list quota units.
            var resolved = await _publicCache.GetOrCreateAsync(
                YoutubeSearchCache.BuildPlaylistQueryCacheKey(trimmed),
                innerCt => ResolvePlaylistIdAsync(trimmed, innerCt),
                lookup => Ttl(!string.IsNullOrEmpty(lookup.PlaylistId)),
                cancelWhenAbandoned: false,
                ct).ConfigureAwait(false);

            playlistId = resolved.PlaylistId;
            if (string.IsNullOrEmpty(playlistId))
            {
                throw new UserFacingException("No matching YouTube playlist was found.");
            }
        }

        var isMix = IsMixPlaylistId(playlistId);
        if (!isMix)
        {
            EnsureConfigured();
        }

        return await _publicCache.GetOrCreateAsync(
            YoutubeSearchCache.BuildPlaylistByIdCacheKey(playlistId),
            innerCt => isMix
                ? FetchMixPlaylistTracksAsync(playlistId, innerCt)
                : FetchPlaylistTracksAsync(playlistId, innerCt),
            tracks => Ttl(tracks.Count > 0),
            cancelWhenAbandoned: isMix,
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        EnsureConfigured();

        var trimmedChannelId = channelId.Trim();
        var clampedMaxResults = ClampMaxResults(maxResults);
        var key = YoutubeSearchCache.BuildChannelTracksCacheKey(trimmedChannelId, clampedMaxResults);

        return await _publicCache.GetOrCreateAsync(
            key,
            innerCt => FetchChannelTracksAsync(trimmedChannelId, clampedMaxResults, innerCt),
            tracks => Ttl(tracks.Count > 0),
            cancelWhenAbandoned: false,
            ct).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string userId,
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var tokens = await _tokenProvider.GetValidTokensAsync(userId, ct).ConfigureAwait(false);
        var credential = GoogleCredential.FromAccessToken(tokens.AccessToken!);
        var clampedMaxResults = ClampMaxResults(maxResults);
        var targetMusicCount = Math.Min(MinLikedTracksPerCall, clampedMaxResults);
        var musicTracks = new List<YoutubeTrack>();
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
                    .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: true, ct)
                    .ConfigureAwait(false);
            }
            catch (YoutubeReauthorizationRequiredException)
            {
                if (await _tokenProvider.ClearRejectedTokensAsync(userId, tokens, ct).ConfigureAwait(false) is not null)
                {
                    throw new UserFacingException("Your YouTube connection changed. Please try again.");
                }

                throw;
            }

            musicTracks.AddRange(
                (response.Items ?? Enumerable.Empty<Video>())
                    .Where(static video => string.Equals(video.Snippet?.CategoryId, MusicCategoryId, StringComparison.Ordinal))
                    .Select(ToTrack)
                    .OfType<YoutubeTrack>());

            var nextToken = string.IsNullOrWhiteSpace(response.NextPageToken) ? null : response.NextPageToken;
            token = string.Equals(nextToken, token, StringComparison.Ordinal) ? null : nextToken;
        }
        while (musicTracks.Count < targetMusicCount && token is not null && ++pages < MaxLikedPagesPerCall);

        return (musicTracks, token);
    }

    internal static bool IsMixPlaylistId(string playlistId) =>
        playlistId.StartsWith("RD", StringComparison.Ordinal);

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
            .Where(static track => string.Equals(track.CategoryId, MusicCategoryId, StringComparison.Ordinal))
            .OrderByDescending(static track => track.ViewCount ?? 0)
            .ThenByDescending(static track => track.PublishedAtUtc ?? DateTime.MinValue)
            .Take(ClampMaxResults(maxResults))
            .ToList()
            .AsReadOnly();

    internal static YoutubeTrack? ToTrack(Video? video)
    {
        if (video is null || !YoutubeIds.IsValidVideoId(video.Id))
        {
            return null;
        }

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
            ViewCount = video.Statistics?.ViewCount is { } views ? (long)views : null,
            LiveBroadcastContent = snippet?.LiveBroadcastContent
        };
    }

    internal static YoutubeTrack? ToTrack(SearchResult? result)
    {
        var videoId = result?.Id?.VideoId;
        if (string.IsNullOrEmpty(videoId) || !YoutubeIds.IsValidVideoId(videoId))
        {
            return null;
        }

        var snippet = result!.Snippet;
        return new YoutubeTrack
        {
            Id = videoId,
            Title = snippet?.Title ?? string.Empty,
            ChannelId = snippet?.ChannelId,
            ChannelTitle = snippet?.ChannelTitle ?? string.Empty,
            ThumbnailUrl = GetThumbnailUrl(snippet?.Thumbnails),
            LargeThumbnailUrl = GetLargeThumbnailUrl(snippet?.Thumbnails),
            PublishedAtUtc = snippet?.PublishedAtDateTimeOffset?.UtcDateTime,
            LiveBroadcastContent = snippet?.LiveBroadcastContent
        };
    }

    internal static YoutubeTrack? ToTrack(PlaylistItem? item)
    {
        var snippet = item?.Snippet;
        var videoId = snippet?.ResourceId?.VideoId;
        if (string.IsNullOrEmpty(videoId)
            || !YoutubeIds.IsValidVideoId(videoId)
            || string.IsNullOrWhiteSpace(snippet?.VideoOwnerChannelId))
        {
            return null;
        }

        return new YoutubeTrack
        {
            Id = videoId,
            Title = snippet.Title ?? string.Empty,
            ChannelId = snippet.VideoOwnerChannelId,
            ChannelTitle = snippet.VideoOwnerChannelTitle ?? string.Empty,
            ThumbnailUrl = GetThumbnailUrl(snippet.Thumbnails),
            LargeThumbnailUrl = GetLargeThumbnailUrl(snippet.Thumbnails)
        };
    }

    internal static IReadOnlyList<YoutubeTrack>? MapMixPlaylistJson(string json, int maxItems)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        YtDlpPlaylistJson? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<YtDlpPlaylistJson>(json, MixJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (parsed?.Entries is null)
        {
            return null;
        }

        return parsed.Entries
            .Where(static entry => entry is not null && YoutubeIds.IsValidVideoId(entry.Id))
            .DistinctBy(static entry => entry!.Id, StringComparer.Ordinal)
            .Take(Math.Max(1, maxItems))
            .Select(static entry => new YoutubeTrack
            {
                Id = entry!.Id!,
                Title = entry.Title ?? string.Empty,
                ThumbnailUrl = entry.Thumbnails?.FirstOrDefault()?.Url,
                ChannelTitle = entry.Channel ?? entry.Uploader ?? string.Empty
            })
            .ToList()
            .AsReadOnly();
    }

    private void EnsureConfigured() => _apiOptions.RequireApiKey();

    private TimeSpan Ttl(bool populated) =>
        populated ? _publicCache.DefaultCacheDuration : _publicCache.EmptyCacheDuration;

    private async Task<CachedVideoLookup> FetchVideoByIdAsync(string videoId, CancellationToken ct)
    {
        // contentDetails is free on top of snippet (videos.list costs 1 unit).
        var request = _youtubeService.Videos.List("snippet,contentDetails");
        request.Id = videoId;

        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, ct)
            .ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault();
        return new CachedVideoLookup(item?.Snippet is not null ? ToTrack(item) : null);
    }

    private async Task<CachedSearchPage> ExecuteSearchAsync(
        string query,
        YoutubeSearchScope scope,
        string? pageToken,
        CancellationToken ct)
    {
        _quotaBudget.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "video";
        request.MaxResults = scope == YoutubeSearchScope.Music ? MusicSearchPageSize : VideoSearchPageSize;
        request.PageToken = pageToken;

        if (scope == YoutubeSearchScope.Music)
        {
            request.VideoCategoryId = MusicCategoryId;
        }

        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, ct)
            .ConfigureAwait(false);

        var tracks = (response.Items ?? Enumerable.Empty<SearchResult>())
            .Select(ToTrack)
            .OfType<YoutubeTrack>()
            .ToList();

        var degraded = false;
        if (scope == YoutubeSearchScope.Music && tracks.Count > 0)
        {
            try
            {
                tracks = await EnrichTracksAsync(tracks, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                degraded = true;
                _logger.LogWarning(
                    "Skipping optional metadata enrichment for search query (length {QueryLength}) ({Reason}).",
                    query.Length,
                    LogRedaction.DescribeException(ex));
            }
        }

        return new CachedSearchPage(tracks.AsReadOnly(), response.NextPageToken, degraded);
    }

    private async Task<CachedPlaylistIdLookup> ResolvePlaylistIdAsync(string query, CancellationToken ct)
    {
        _quotaBudget.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "playlist";
        request.MaxResults = 5;

        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, ct)
            .ConfigureAwait(false);

        var playlistId = response.Items?
            .FirstOrDefault(static x => !string.IsNullOrEmpty(x.Id?.PlaylistId))?
            .Id.PlaylistId;

        return new CachedPlaylistIdLookup(string.IsNullOrEmpty(playlistId) ? null : playlistId);
    }

    private async Task<IReadOnlyList<YoutubeTrack>> FetchPlaylistTracksAsync(string playlistId, CancellationToken ct)
    {
        var maxItems = Math.Max(1, _limits.MaxPlaylistItems);
        var maxPages = (maxItems + PlaylistPageSize - 1) / PlaylistPageSize;
        var tracks = new List<YoutubeTrack>(Math.Min(maxItems, 200));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;

        for (var page = 0; page < maxPages && tracks.Count < maxItems; page++)
        {
            var request = _youtubeService.PlaylistItems.List("snippet");
            request.PlaylistId = playlistId;
            request.MaxResults = PlaylistPageSize;
            request.PageToken = pageToken;

            PlaylistItemListResponse response;
            try
            {
                response = await request
                    .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, ct)
                    .ConfigureAwait(false);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                throw new UserFacingException(
                    "Could not load that YouTube playlist. It may be private or unavailable.",
                    ex);
            }

            foreach (var item in response.Items ?? Enumerable.Empty<PlaylistItem>())
            {
                if (ToTrack(item) is { } track && seen.Add(track.Id))
                {
                    tracks.Add(track);
                    if (tracks.Count >= maxItems)
                    {
                        break;
                    }
                }
            }

            var nextToken = string.IsNullOrWhiteSpace(response.NextPageToken) ? null : response.NextPageToken;
            if (nextToken is null || string.Equals(nextToken, pageToken, StringComparison.Ordinal))
            {
                break;
            }

            pageToken = nextToken;
        }

        return tracks.AsReadOnly();
    }

    private async Task<IReadOnlyList<YoutubeTrack>> FetchMixPlaylistTracksAsync(string playlistId, CancellationToken ct)
    {
        var result = await _jobScheduler.RunUnscopedAsync(
            AudioJobKind.Download,
            laneCt => AsyncTimeout.RunAsync(
                _limits.DownloadTimeout,
                timeoutCt => _ytDlp.RunAsync(
                    YoutubeDownloadPolicy.BuildPlaylistArguments(_limits, playlistId),
                    Path.GetTempPath(),
                    timeoutCt),
                timeout =>
                {
                    _logger.LogWarning(
                        "yt-dlp timed out trying to fetch YouTube mix playlist '{PlaylistId}' after {Timeout}.",
                        playlistId,
                        timeout);
                    return UserFacingException.DownloadTimedOut(timeout);
                },
                laneCt),
            ct).ConfigureAwait(false);

        var tracks = result.ExitCode == 0
            ? MapMixPlaylistJson(result.StandardOutput, _limits.MaxPlaylistItems)
            : null;
        if (tracks is null)
        {
            _logger.LogWarning(
                "yt-dlp failed to fetch YouTube mix playlist '{PlaylistId}' (exit {ExitCode}, stderr: {ErrorSummary})",
                playlistId,
                result.ExitCode,
                result.ErrorSummary);
            throw new UserFacingException("Could not load that YouTube playlist. It may be private or unavailable.");
        }

        return tracks;
    }

    private async Task<IReadOnlyList<YoutubeTrack>> FetchChannelTracksAsync(
        string channelId,
        int clampedMaxResults,
        CancellationToken ct)
    {
        if (!TryGetUploadsPlaylistId(channelId, out var uploadsPlaylistId))
        {
            return Array.Empty<YoutubeTrack>();
        }

        // Using the channel's uploads playlist (playlistItems.list = 1 unit) plus
        // videos.list (1 unit) costs 2 quota units instead of search.list (101 units).
        var playlistRequest = _youtubeService.PlaylistItems.List("contentDetails");
        playlistRequest.PlaylistId = uploadsPlaylistId;
        playlistRequest.MaxResults = PlaylistPageSize;

        PlaylistItemListResponse response;
        try
        {
            response = await playlistRequest
                .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, ct)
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

        var details = await GetTracksByIdsAsync(videoIds, ct).ConfigureAwait(false);
        return SelectTopMusicTracks(details, clampedMaxResults);
    }

    private async Task<IReadOnlyList<YoutubeTrack>> GetTracksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken ct)
    {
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
                .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, ct)
                .ConfigureAwait(false);
            tracks.AddRange(
                (response.Items ?? Enumerable.Empty<Video>())
                    .Select(ToTrack)
                    .OfType<YoutubeTrack>());
        }

        return tracks;
    }

    private async Task<List<YoutubeTrack>> EnrichTracksAsync(
        IReadOnlyList<YoutubeTrack> tracks,
        CancellationToken ct)
    {
        var details = await GetTracksByIdsAsync(tracks.Select(static t => t.Id), ct).ConfigureAwait(false);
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
                ? track with
                {
                    Title = string.IsNullOrWhiteSpace(detail.Title) ? track.Title : detail.Title,
                    ChannelId = detail.ChannelId ?? track.ChannelId,
                    ChannelTitle = string.IsNullOrWhiteSpace(detail.ChannelTitle) ? track.ChannelTitle : detail.ChannelTitle,
                    ThumbnailUrl = detail.ThumbnailUrl ?? track.ThumbnailUrl,
                    LargeThumbnailUrl = detail.LargeThumbnailUrl ?? track.LargeThumbnailUrl,
                    PublishedAtUtc = detail.PublishedAtUtc ?? track.PublishedAtUtc,
                    Duration = detail.Duration ?? track.Duration,
                    ViewCount = detail.ViewCount ?? track.ViewCount,
                    CategoryId = detail.CategoryId ?? track.CategoryId,
                    LiveBroadcastContent = detail.LiveBroadcastContent ?? track.LiveBroadcastContent
                }
                : track)
            .ToList();
    }

    private static int ClampMaxResults(int maxResults) => Math.Clamp(maxResults, 1, 50);

    // 16:9 without letterboxing (~15 KB). High (480x360) and Standard (640x480) are 4:3 with black bars.
    private static string? GetThumbnailUrl(ThumbnailDetails? thumbnails) =>
        thumbnails?.Medium?.Url
        ?? thumbnails?.High?.Url
        ?? thumbnails?.Default__?.Url;

    private static string? GetLargeThumbnailUrl(ThumbnailDetails? thumbnails) =>
        thumbnails?.Maxres?.Url
        ?? thumbnails?.Standard?.Url
        ?? GetThumbnailUrl(thumbnails);

    private sealed record CachedVideoLookup(YoutubeTrack? Track);

    private sealed record CachedPlaylistIdLookup(string? PlaylistId);

    private sealed record CachedSearchPage(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken, bool Degraded);

    internal sealed record YtDlpPlaylistJson(
        IReadOnlyList<YtDlpEntryJson>? Entries);

    internal sealed record YtDlpEntryJson(
        string? Id,
        string? Title,
        IReadOnlyList<YtDlpThumbnailJson>? Thumbnails,
        string? Channel,
        string? Uploader);

    internal sealed record YtDlpThumbnailJson(string? Url);
}
