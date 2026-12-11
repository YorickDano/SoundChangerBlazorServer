using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;
using YoutubeDLSharp;
using YoutubeDLSharp.Options;

namespace SoundChanger.Infrastructure.YouTube;

public sealed class YoutubeDownloader : IYoutubeDownloader, IDisposable
{
    // search.list costs 100 of the default 10,000 daily API units, so identical
    // searches from any visitor are served from memory.
    private static readonly TimeSpan SearchCacheDuration = TimeSpan.FromMinutes(30);
    private const int MaxCacheableQueryLength = 200;

    private readonly YouTubeService _youTubeService;
    private readonly IMemoryCache? _cache;
    private readonly AudioLimitsOptions _limits;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly string _apiKey;
    private readonly string _baseVideoUrl;
    private readonly string _basePlaylistUrl;
    private readonly ILogger<YoutubeDownloader> _logger;

    public YoutubeDownloader(
        AudioStorageOptions storageOptions,
        IOptions<YoutubeApiSettings> youtubeApiSettings,
        IOptions<YoutubeDownloaderSettings> youtubeDownloadSettings,
        ILogger<YoutubeDownloader>? logger = null,
        IMemoryCache? cache = null,
        AudioLimitsOptions? limits = null)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentNullException.ThrowIfNull(youtubeApiSettings);
        ArgumentNullException.ThrowIfNull(youtubeDownloadSettings);

        _apiKey = youtubeApiSettings.Value.ApiKey;
        _youTubeService = new YouTubeService(new BaseClientService.Initializer
        {
            ApiKey = _apiKey,
            ApplicationName = "YouTubeMusicApp"
        });
        _baseVideoUrl = youtubeDownloadSettings.Value.BaseVideoUrl;
        _basePlaylistUrl = youtubeDownloadSettings.Value.BasePlaylistUrl;
        _logger = logger ?? NullLogger<YoutubeDownloader>.Instance;
        _cache = cache;
        _limits = limits ?? new AudioLimitsOptions();

        var isWindows = OperatingSystem.IsWindows();
        var toolsPath = storageOptions.EffectiveToolsPath;
        var bundledYtDlp = Path.Combine(toolsPath, "yt-dlp.exe");
        var bundledFfmpeg = Path.Combine(toolsPath, "ffmpeg.exe");

        // Prefer bundled Windows binaries when present; otherwise fall back to PATH
        // (which is also how Linux / Docker resolves globally installed tools).
        _ytDlpPath = isWindows && File.Exists(bundledYtDlp) ? bundledYtDlp : "yt-dlp";
        _ffmpegPath = isWindows && File.Exists(bundledFfmpeg) ? bundledFfmpeg : "ffmpeg";
    }

    public Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default) =>
        Download(videoId, outputDirectory, AudioConversionFormat.Mp3, cancellationToken);

    public async Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        string outputDirectory,
        AudioConversionFormat audioFormat,
        CancellationToken cancellationToken = default)
    {
        if (!YoutubeIdValidator.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        EnsureApiKey();

        // Check metadata first so long videos and live streams are rejected
        // before yt-dlp spends bandwidth, CPU, and workspace quota on them.
        var (video, duration, liveBroadcastContent) = await GetVideoDetailsAsync(videoId, cancellationToken)
            .ConfigureAwait(false);
        YoutubeDownloadPolicy.EnsureDownloadAllowed(duration, liveBroadcastContent, _limits);

        Directory.CreateDirectory(outputDirectory);
        var youtubeDl = CreateYoutubeDl(outputDirectory);
        var result = await youtubeDl
            .RunAudioDownload(_baseVideoUrl + videoId, audioFormat, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Data) || !File.Exists(result.Data))
        {
            var errorText = result.ErrorOutput is { Length: > 0 }
                ? string.Join(" | ", result.ErrorOutput)
                : "No error output reported.";
            _logger.LogWarning(
                "yt-dlp failed to download YouTube video '{VideoId}': {ErrorOutput}",
                videoId,
                errorText);
            return (video, string.Empty);
        }

        return (video, result.Data);
    }

    public async Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default)
    {
        var (video, _, _) = await GetVideoDetailsAsync(id, cancellationToken).ConfigureAwait(false);
        return video;
    }

    public async Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        EnsureApiKey();

        return await GetOrCreateCachedAsync(
            "yt:search:video:",
            query,
            () => SearchVideosAsync(query, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<(YoutubeVideo Video, TimeSpan Duration, string? LiveBroadcastContent)> GetVideoDetailsAsync(
        string id,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        EnsureApiKey();

        // contentDetails is free on top of snippet (videos.list costs 1 unit).
        var search = _youTubeService.Videos.List("snippet,contentDetails");
        search.Id = id;
        var response = await search.ExecuteAsync(cancellationToken)
                                   .ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault()
                   ?? throw new InvalidOperationException($"YouTube video '{id}' was not found.");
        var snippet = item.Snippet
                      ?? throw new InvalidOperationException($"YouTube video '{id}' has no metadata.");

        var video = new YoutubeVideo
        {
            Title = snippet.Title ?? string.Empty,
            Url = _baseVideoUrl + item.Id,
            ImgUrl = snippet.Thumbnails?.Medium?.Url ?? string.Empty,
            Id = item.Id,
            ChannelTitle = snippet.ChannelTitle ?? string.Empty
        };

        var duration = YoutubeDownloadPolicy.ParseIsoDuration(item.ContentDetails?.Duration);
        return (video, duration, snippet.LiveBroadcastContent);
    }

    private async Task<List<YoutubeVideo>> SearchVideosAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var search = _youTubeService.Search.List("snippet");
        search.Q = query;
        search.Type = "video";
        search.MaxResults = 10;

        var response = await search.ExecuteAsync(cancellationToken).ConfigureAwait(false);

        var items = response.Items ?? Enumerable.Empty<SearchResult>();

        return items.Where(x => !string.IsNullOrEmpty(x.Id?.VideoId))
                    .Select(x => new YoutubeVideo
                    {
                        Title = x.Snippet?.Title ?? string.Empty,
                        Url = _baseVideoUrl + x.Id.VideoId,
                        ImgUrl = x.Snippet?.Thumbnails?.Medium?.Url ?? string.Empty,
                        Id = x.Id.VideoId,
                        ChannelTitle = x.Snippet?.ChannelTitle ?? string.Empty
                    })
                    .ToList();
    }

    public async Task<YoutubePlaylist> GetPlaylistAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        return await GetOrCreateCachedAsync(
            "yt:search:playlist:",
            query,
            () => FetchPlaylistAsync(query, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<YoutubePlaylist> FetchPlaylistAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var playlistId = YoutubeUrlParser.ExtractPlaylistId(query);

        if (string.IsNullOrEmpty(playlistId))
        {
            EnsureApiKey();
            var searchListResponse = await GetSearchRequest(query)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
            playlistId = searchListResponse.Items?
                .FirstOrDefault(x => !string.IsNullOrEmpty(x.Id?.PlaylistId))?
                .Id.PlaylistId;
        }

        if (string.IsNullOrEmpty(playlistId))
        {
            throw new InvalidOperationException($"YouTube playlist '{query}' was not found.");
        }

        var youtubeDl = CreateYoutubeDl(outputDirectory: null);
        var result = await youtubeDl
            .RunVideoDataFetch(_basePlaylistUrl + Uri.EscapeDataString(playlistId), cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success || result.Data?.Entries is null)
        {
            var errorText = result.ErrorOutput is { Length: > 0 }
                ? string.Join(" | ", result.ErrorOutput)
                : "No error output reported.";
            _logger.LogWarning(
                "yt-dlp failed to fetch YouTube playlist '{PlaylistId}': {ErrorOutput}",
                playlistId,
                errorText);
            throw new InvalidOperationException($"Could not load YouTube playlist '{query}'.");
        }

        return new YoutubePlaylist
        {
            Id = playlistId,
            Title = result.Data.Title ?? string.Empty,
            Url = _basePlaylistUrl + playlistId,
            ImgUrl = result.Data.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty,
            Videos = result.Data.Entries
                .Where(x => !string.IsNullOrEmpty(x.ID))
                .Take(_limits.EffectiveMaxPlaylistItems)
                .Select(x => new YoutubeVideo
                {
                    Id = x.ID,
                    Title = x.Title ?? string.Empty,
                    Url = x.Url ?? _baseVideoUrl + x.ID,
                    ImgUrl = x.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty,
                    ChannelTitle = x.Channel ?? x.Uploader ?? string.Empty
                })
                .ToList()
        };
    }

    public void Dispose() => _youTubeService.Dispose();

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

    /// <summary>
    /// Serves public (API key only, never per-user) results from the shared
    /// cache. Only successful results are cached; failures are retried.
    /// </summary>
    private async Task<T> GetOrCreateCachedAsync<T>(string keyPrefix, string query, Func<Task<T>> factory)
        where T : class
    {
        var normalized = query.Trim().ToLowerInvariant();
        if (_cache is null || normalized.Length > MaxCacheableQueryLength)
        {
            return await factory().ConfigureAwait(false);
        }

        var key = keyPrefix + normalized;
        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            return cached;
        }

        var value = await factory().ConfigureAwait(false);
        _cache.Set(key, value, SearchCacheDuration);
        return value;
    }

    private SearchResource.ListRequest GetSearchRequest(string query)
    {
        var searchRequest = _youTubeService.Search.List("snippet");
        searchRequest.Q = query;
        searchRequest.Type = "playlist";
        searchRequest.MaxResults = 5;

        return searchRequest;
    }

    private void EnsureApiKey()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException(
                "YouTube is not configured. Set YoutubeApiSettings:ApiKey.");
        }
    }
}
