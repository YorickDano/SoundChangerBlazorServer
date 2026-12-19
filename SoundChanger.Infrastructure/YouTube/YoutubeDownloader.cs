using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;
using YoutubeDLSharp;
using YoutubeDLSharp.Options;

namespace SoundChanger.Infrastructure.YouTube;

public sealed class YoutubeDownloader : IYoutubeDownloader
{
    private readonly YouTubeService _youtubeService;
    private readonly YoutubeSearchCache _searchCache;
    private readonly YoutubeQuotaBudget? _quotaBudget;
    private readonly AudioJobScheduler? _jobScheduler;
    private readonly YoutubeApiOptions _apiOptions;
    private readonly AudioLimitsOptions _limits;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly string _baseVideoUrl;
    private readonly string _basePlaylistUrl;
    private readonly ILogger<YoutubeDownloader> _logger;

    public YoutubeDownloader(
        IOptions<YoutubeApiOptions> youtubeApiOptions,
        IOptions<YoutubeDownloaderOptions> youtubeDownloaderOptions,
        YouTubeService youtubeService,
        YoutubeSearchCache searchCache,
        AudioLimitsOptions? limits = null,
        ExternalToolsOptions? externalTools = null,
        ILogger<YoutubeDownloader>? logger = null,
        YoutubeQuotaBudget? quotaBudget = null,
        AudioJobScheduler? jobScheduler = null)
    {
        ArgumentNullException.ThrowIfNull(youtubeApiOptions);
        ArgumentNullException.ThrowIfNull(youtubeDownloaderOptions);

        _apiOptions = youtubeApiOptions.Value;
        _youtubeService = youtubeService ?? throw new ArgumentNullException(nameof(youtubeService));
        _searchCache = searchCache ?? throw new ArgumentNullException(nameof(searchCache));
        _quotaBudget = quotaBudget;
        _jobScheduler = jobScheduler;
        _baseVideoUrl = youtubeDownloaderOptions.Value.BaseVideoUrl;
        _basePlaylistUrl = youtubeDownloaderOptions.Value.BasePlaylistUrl;
        _limits = limits ?? new AudioLimitsOptions();
        _logger = logger ?? NullLogger<YoutubeDownloader>.Instance;

        var tools = externalTools ?? new ExternalToolsOptions();
        _ytDlpPath = tools.ResolveYtDlpPath(YoutubeDLSharp.Utils.YtDlpBinaryName);
        _ffmpegPath = tools.ResolveFFmpegPath(YoutubeDLSharp.Utils.FfmpegBinaryName);
    }

    public Task<(YoutubeVideo Video, string FilePath)> DownloadAudioAsync(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default) =>
        DownloadAsync(videoId, outputDirectory, AudioConversionFormat.Mp3, cancellationToken);

    private async Task<(YoutubeVideo Video, string FilePath)> DownloadAsync(
        string videoId,
        string outputDirectory,
        AudioConversionFormat audioFormat,
        CancellationToken cancellationToken)
    {
        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        // Check metadata first so long videos and live streams are rejected
        // before yt-dlp spends bandwidth, CPU, and workspace quota on them.
        var (video, duration, liveBroadcastContent) = await GetVideoDetailsAsync(videoId, cancellationToken)
            .ConfigureAwait(false);
        YoutubeDownloadPolicy.EnsureDownloadAllowed(duration, liveBroadcastContent, _limits);

        Directory.CreateDirectory(outputDirectory);
        var callerProvidedStaging = IsStagingDirectory(outputDirectory);
        var workDir = callerProvidedStaging
            ? outputDirectory
            : Path.Combine(outputDirectory, ".dl", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            var youtubeDl = CreateYoutubeDl(workDir);
            var overrides = YoutubeDownloadPolicy.BuildDownloadOptions(_limits);

            var result = await youtubeDl.RunAudioDownload(
                YoutubeIds.VideoUrl(videoId, _baseVideoUrl),
                audioFormat,
                cancellationToken,
                overrideOptions: overrides).ConfigureAwait(false);

            if (!result.Success || string.IsNullOrWhiteSpace(result.Data) || !File.Exists(result.Data))
            {
                _logger.LogWarning(
                    "yt-dlp failed to download YouTube video '{VideoId}': {ErrorOutput}",
                    videoId,
                    FormatErrorOutput(result.ErrorOutput));
                throw new UserFacingException("Could not download this track. It may be unavailable or blocked by YouTube.");
            }

            var finalPath = callerProvidedStaging
                ? result.Data
                : MoveToOutputDirectory(result.Data, outputDirectory);
            return (video, finalPath);
        }
        finally
        {
            if (!callerProvidedStaging)
            {
                StorageFileHelper.TryDeleteDirectory(workDir);
            }
        }
    }

    public async Task<YoutubeVideo?> GetVideoAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        _apiOptions.RequireApiKey();

        var key = YoutubeSearchCache.BuildVideoByIdCacheKey(videoId);
        var lookup = await _searchCache.GetOrCreateAsync(
            key,
            () => FetchVideoSummaryByIdAsync(videoId, CancellationToken.None),
            cancellationToken,
            getCacheDuration: result => result.Video is not null
                ? _searchCache.DefaultCacheDuration
                : _searchCache.EmptyCacheDuration).ConfigureAwait(false);

        return lookup.Video;
    }

    public async Task<IReadOnlyList<YoutubeVideo>> SearchVideosAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        _apiOptions.RequireApiKey();

        var trimmedQuery = query.Trim();

        // Direct YouTube video URLs/IDs resolve via videos.list (1 unit) instead of search.list (100 units).
        if (YoutubeIds.TryParseVideoId(trimmedQuery, out var directVideoId))
        {
            var video = await GetVideoAsync(directVideoId, cancellationToken).ConfigureAwait(false);
            return video is not null ? [video] : [];
        }

        if (trimmedQuery.Length > YoutubeApiOptions.MaxSearchQueryLength)
        {
            throw new UserFacingException(
                $"Search query is too long (maximum {YoutubeApiOptions.MaxSearchQueryLength} characters).");
        }

        var key = YoutubeSearchCache.BuildVideoSearchCacheKey(trimmedQuery);
        return await _searchCache.GetOrCreateAsync(
            key,
            () => ExecuteVideoSearchAsync(trimmedQuery, CancellationToken.None),
            cancellationToken,
            getCacheDuration: videos => videos.Count > 0
                ? _searchCache.DefaultCacheDuration
                : _searchCache.EmptyCacheDuration).ConfigureAwait(false);
    }

    public async Task<YoutubePlaylist> GetPlaylistAsync(
        string playlistUrlOrQuery,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistUrlOrQuery);

        var (key, playlistId) = YoutubeSearchCache.ResolvePlaylistCacheKey(playlistUrlOrQuery);
        if (string.IsNullOrEmpty(playlistId))
        {
            // Cache both hits (30 min) and misses (5 min) under the free-text query key so
            // repeated empty playlist searches do not repeatedly burn 100 search.list quota units.
            var resolved = await _searchCache.GetOrCreateAsync(
                key,
                () => ResolvePlaylistIdAsync(playlistUrlOrQuery, CancellationToken.None),
                cancellationToken,
                getCacheDuration: lookup => !string.IsNullOrEmpty(lookup.PlaylistId)
                    ? _searchCache.DefaultCacheDuration
                    : _searchCache.EmptyCacheDuration).ConfigureAwait(false);

            playlistId = resolved.PlaylistId;
            if (string.IsNullOrEmpty(playlistId))
            {
                throw new UserFacingException("No matching YouTube playlist was found.");
            }
        }

        return await _searchCache.GetOrCreateCancellableAsync(
            YoutubeSearchCache.BuildPlaylistByIdCacheKey(playlistId),
            ct => FetchPlaylistByIdAsync(playlistId, ct),
            cancellationToken,
            getCacheDuration: playlist => playlist.Videos.Count > 0
                ? _searchCache.DefaultCacheDuration
                : _searchCache.EmptyCacheDuration).ConfigureAwait(false);
    }

    private async Task<CachedVideoLookup> FetchVideoSummaryByIdAsync(
        string videoId,
        CancellationToken cancellationToken)
    {
        var request = _youtubeService.Videos.List("snippet");
        request.Id = videoId;
        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault();
        if (item?.Snippet is null || string.IsNullOrWhiteSpace(item.Id))
        {
            return new CachedVideoLookup(null);
        }

        return new CachedVideoLookup(new YoutubeVideo
        {
            Title = item.Snippet.Title ?? string.Empty,
            Url = YoutubeIds.VideoUrl(item.Id, _baseVideoUrl),
            ThumbnailUrl = item.Snippet.Thumbnails?.Medium?.Url ?? string.Empty,
            Id = item.Id,
            ChannelTitle = item.Snippet.ChannelTitle ?? string.Empty
        });
    }

    private sealed record CachedVideoLookup(YoutubeVideo? Video);

    private sealed record CachedPlaylistIdLookup(string? PlaylistId);

    private async Task<(YoutubeVideo Video, TimeSpan Duration, string? LiveBroadcastContent)> GetVideoDetailsAsync(
        string id,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        _apiOptions.RequireApiKey();

        // contentDetails is free on top of snippet (videos.list costs 1 unit).
        var request = _youtubeService.Videos.List("snippet,contentDetails");
        request.Id = id;
        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault()
                   ?? throw new UserFacingException("That YouTube video could not be found.");
        var snippet = item.Snippet
                      ?? throw new UserFacingException("That YouTube video has no available metadata.");

        var video = new YoutubeVideo
        {
            Title = snippet.Title ?? string.Empty,
            Url = _baseVideoUrl + item.Id,
            ThumbnailUrl = snippet.Thumbnails?.Medium?.Url ?? string.Empty,
            Id = item.Id,
            ChannelTitle = snippet.ChannelTitle ?? string.Empty
        };

        var duration = YoutubeDownloadPolicy.ParseIsoDuration(item.ContentDetails?.Duration);
        return (video, duration, snippet.LiveBroadcastContent);
    }

    private async Task<IReadOnlyList<YoutubeVideo>> ExecuteVideoSearchAsync(
        string query,
        CancellationToken cancellationToken)
    {
        _quotaBudget?.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "video";
        request.MaxResults = 10;

        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var items = response.Items ?? Enumerable.Empty<SearchResult>();

        return items.Where(x => !string.IsNullOrEmpty(x.Id?.VideoId))
                    .Select(x => new YoutubeVideo
                    {
                        Title = x.Snippet?.Title ?? string.Empty,
                        Url = _baseVideoUrl + x.Id.VideoId,
                        ThumbnailUrl = x.Snippet?.Thumbnails?.Medium?.Url ?? string.Empty,
                        Id = x.Id.VideoId,
                        ChannelTitle = x.Snippet?.ChannelTitle ?? string.Empty
                    })
                    .ToList()
                    .AsReadOnly();
    }

    private async Task<CachedPlaylistIdLookup> ResolvePlaylistIdAsync(
        string query,
        CancellationToken cancellationToken)
    {
        _apiOptions.RequireApiKey();
        var trimmed = query.Trim();
        if (trimmed.Length > YoutubeApiOptions.MaxSearchQueryLength)
        {
            throw new UserFacingException(
                $"Search query is too long (maximum {YoutubeApiOptions.MaxSearchQueryLength} characters).");
        }

        _quotaBudget?.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = trimmed;
        request.Type = "playlist";
        request.MaxResults = 5;

        var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var playlistId = response.Items?
            .FirstOrDefault(x => !string.IsNullOrEmpty(x.Id?.PlaylistId))?
            .Id.PlaylistId;

        return new CachedPlaylistIdLookup(string.IsNullOrEmpty(playlistId) ? null : playlistId);
    }

    private async Task<YoutubePlaylist> FetchPlaylistByIdAsync(
        string playlistId,
        CancellationToken cancellationToken)
    {
        var result = await RunDownloadLaneAsync(
            ct => AsyncTimeout.RunAsync(
                _limits.DownloadTimeout,
                timeoutCt =>
                {
                    var youtubeDl = CreateYoutubeDl(outputDirectory: null);
                    return youtubeDl.RunVideoDataFetch(
                        _basePlaylistUrl + Uri.EscapeDataString(playlistId),
                        timeoutCt,
                        overrideOptions: YoutubeDownloadPolicy.BuildPlaylistOptions(_limits));
                },
                timeout =>
                {
                    _logger.LogWarning(
                        "yt-dlp timed out trying to fetch YouTube playlist '{PlaylistId}' after {Timeout}.",
                        playlistId,
                        timeout);
                    return AudioLimitExceededException.DownloadTimedOut(timeout);
                },
                ct),
            cancellationToken).ConfigureAwait(false);

        if (!result.Success || result.Data?.Entries is null)
        {
            _logger.LogWarning(
                "yt-dlp failed to fetch YouTube playlist '{PlaylistId}': {ErrorOutput}",
                playlistId,
                FormatErrorOutput(result.ErrorOutput));
            throw new UserFacingException("Could not load that YouTube playlist. It may be private or unavailable.");
        }

        return new YoutubePlaylist
        {
            Id = playlistId,
            Title = result.Data.Title ?? string.Empty,
            Url = _basePlaylistUrl + playlistId,
            ThumbnailUrl = result.Data.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty,
            Videos = result.Data.Entries
                .Where(x => !string.IsNullOrEmpty(x.ID))
                .Take(Math.Max(1, _limits.MaxPlaylistItems))
                .Select(x => new YoutubeVideo
                {
                    Id = x.ID,
                    Title = x.Title ?? string.Empty,
                    Url = x.Url ?? _baseVideoUrl + x.ID,
                    ThumbnailUrl = x.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty,
                    ChannelTitle = x.Channel ?? x.Uploader ?? string.Empty
                })
                .ToList()
                .AsReadOnly()
        };
    }

    private Task<T> RunDownloadLaneAsync<T>(
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken) =>
        _jobScheduler is not null
            ? _jobScheduler.RunUnscopedAsync(AudioJobKind.Download, job, cancellationToken)
            : job(cancellationToken);

    private static string MoveToOutputDirectory(string sourcePath, string outputDirectory)
    {
        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "download";
        }

        var candidate = Path.Combine(outputDirectory, baseName + extension);
        var suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(outputDirectory, $"{baseName}_{++suffix}{extension}");
        }

        File.Move(sourcePath, candidate);
        return candidate;
    }

    private static bool IsStagingDirectory(string directory)
    {
        var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        return !string.IsNullOrEmpty(parent)
            && string.Equals(Path.GetFileName(parent), ".dl", StringComparison.OrdinalIgnoreCase);
    }

    private YoutubeDL CreateYoutubeDl(string? outputDirectory)
    {
        var youtubeDl = new YoutubeDL
        {
            YoutubeDLPath = _ytDlpPath,
            FFmpegPath = _ffmpegPath,
            // Video IDs are unique, URL-safe and avoid collisions between
            // tracks with identical titles.
            OutputFileTemplate = "%(id)s.%(ext)s"
        };

        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            youtubeDl.OutputFolder = outputDirectory;
        }

        return youtubeDl;
    }

    private static string FormatErrorOutput(string[]? errorOutput) =>
        errorOutput is { Length: > 0 }
            ? string.Join(" | ", errorOutput)
            : "No error output reported.";
}
