using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;
using YoutubeDLSharp;
using YoutubeDLSharp.Options;

namespace SoundChanger.Infrastructure.YouTube;

public sealed class YoutubeDownloader : IYoutubeDownloader, IDisposable
{
    private readonly YouTubeService _youTubeService;
    private readonly YoutubeSearchCache _searchCache = new();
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
        var overrides = YoutubeDownloadPolicy.BuildDownloadOptions(_limits);

        var result = await RunWithDownloadTimeoutAsync(
            "download YouTube video",
            videoId,
            ct => youtubeDl.RunAudioDownload(
                _baseVideoUrl + videoId,
                audioFormat,
                ct,
                overrideOptions: overrides),
            cancellationToken).ConfigureAwait(false);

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

        var key = YoutubeSearchCache.BuildVideoSearchCacheKey(query);
        return await _searchCache.GetOrCreateAsync(
            key,
            () => SearchVideosAsync(query.Trim(), CancellationToken.None),
            cancellationToken).ConfigureAwait(false);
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
                   ?? throw new UserFacingException("That YouTube video could not be found.");
        var snippet = item.Snippet
                      ?? throw new UserFacingException("That YouTube video has no available metadata.");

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

        var (key, playlistId) = YoutubeSearchCache.BuildPlaylistCacheKey(query);
        if (string.IsNullOrEmpty(playlistId))
        {
            // Cache only the resolved playlist ID under the free-text query key so the
            // full YoutubePlaylist payload lives exclusively under the canonical ID key.
            playlistId = await _searchCache.GetOrCreateAsync(
                key,
                () => ResolvePlaylistIdAsync(query, CancellationToken.None),
                cancellationToken).ConfigureAwait(false);
        }

        return await _searchCache.GetOrCreateAsync(
            YoutubeSearchCache.BuildPlaylistByIdCacheKey(playlistId),
            () => FetchPlaylistByIdAsync(playlistId, query, CancellationToken.None),
            cancellationToken,
            shouldCache: static playlist => playlist.Videos?.Any() == true).ConfigureAwait(false);
    }

    private async Task<string> ResolvePlaylistIdAsync(
        string query,
        CancellationToken cancellationToken)
    {
        EnsureApiKey();
        var searchListResponse = await GetSearchRequest(query)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
        var playlistId = searchListResponse.Items?
            .FirstOrDefault(x => !string.IsNullOrEmpty(x.Id?.PlaylistId))?
            .Id.PlaylistId;

        if (string.IsNullOrEmpty(playlistId))
        {
            throw new UserFacingException("No matching YouTube playlist was found.");
        }

        return playlistId;
    }

    private async Task<YoutubePlaylist> FetchPlaylistByIdAsync(
        string playlistId,
        string originalQuery,
        CancellationToken cancellationToken)
    {
        var youtubeDl = CreateYoutubeDl(outputDirectory: null);
        var result = await RunWithDownloadTimeoutAsync(
            "fetch YouTube playlist",
            playlistId,
            ct => youtubeDl.RunVideoDataFetch(
                _basePlaylistUrl + Uri.EscapeDataString(playlistId),
                ct,
                overrideOptions: new OptionSet { SocketTimeout = YoutubeDownloadPolicy.DefaultSocketTimeoutSeconds }),
            cancellationToken).ConfigureAwait(false);

        if (!result.Success || result.Data?.Entries is null)
        {
            var errorText = result.ErrorOutput is { Length: > 0 }
                ? string.Join(" | ", result.ErrorOutput)
                : "No error output reported.";
            _logger.LogWarning(
                "yt-dlp failed to fetch YouTube playlist '{PlaylistId}': {ErrorOutput}",
                playlistId,
                errorText);
            throw new UserFacingException("Could not load that YouTube playlist. It may be private or unavailable.");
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

    public void Dispose()
    {
        _youTubeService.Dispose();
        _searchCache.Dispose();
    }

    private Task<T> RunWithDownloadTimeoutAsync<T>(
        string operation,
        string targetId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken) =>
        AsyncTimeout.RunAsync(
            _limits.DownloadTimeout,
            action,
            timeout =>
            {
                _logger.LogWarning(
                    "yt-dlp timed out trying to {Operation} '{TargetId}' after {Timeout}.",
                    operation,
                    targetId,
                    timeout);
                return AudioLimitExceededException.DownloadTimedOut(timeout);
            },
            cancellationToken);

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
