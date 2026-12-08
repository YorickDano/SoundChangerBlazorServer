using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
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
    private readonly YouTubeService _youTubeService;
    private readonly YoutubeDL _youtubeDL;
    private readonly string _apiKey;
    private readonly string _baseVideoUrl;
    private readonly string _basePlaylistUrl;
    private readonly ILogger<YoutubeDownloader> _logger;

    public YoutubeDownloader(
        AudioStorageOptions storageOptions,
        IOptions<YoutubeApiSettings> youtubeApiSettings,
        IOptions<YoutubeDownloaderSettings> youtubeDownloadSettings,
        ILogger<YoutubeDownloader>? logger = null)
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

        var isWindows = OperatingSystem.IsWindows();
        var toolsPath = storageOptions.EffectiveToolsPath;
        var bundledYtDlp = Path.Combine(toolsPath, "yt-dlp.exe");
        var bundledFfmpeg = Path.Combine(toolsPath, "ffmpeg.exe");
        _youtubeDL = new YoutubeDL
        {
            // Prefer bundled Windows binaries when present; otherwise fall back to PATH
            // (which is also how Linux / Docker resolves globally installed tools).
            YoutubeDLPath = isWindows && File.Exists(bundledYtDlp) ? bundledYtDlp : "yt-dlp",
            FFmpegPath = isWindows && File.Exists(bundledFfmpeg) ? bundledFfmpeg : "ffmpeg",
            OutputFolder = storageOptions.RootPath,
            // Video IDs are unique, URL-safe and avoid collisions between
            // tracks with identical titles.
            OutputFileTemplate = "%(id)s.%(ext)s"
        };
    }

    public Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        CancellationToken cancellationToken = default) =>
        Download(videoId, AudioConversionFormat.Mp3, cancellationToken);

    public async Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        AudioConversionFormat audioFormat,
        CancellationToken cancellationToken = default)
    {
        if (!YoutubeIdValidator.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        EnsureApiKey();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var videoTask = GetVideo(videoId, linkedCts.Token);
        var downloadTask = _youtubeDL.RunAudioDownload(
            _baseVideoUrl + videoId, audioFormat, linkedCts.Token);

        YoutubeVideo video;
        try
        {
            video = await videoTask.ConfigureAwait(false);
        }
        catch
        {
            await linkedCts.CancelAsync().ConfigureAwait(false);
            await CleanupFailedDownloadAsync(downloadTask).ConfigureAwait(false);
            throw;
        }

        var result = await downloadTask.ConfigureAwait(false);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Data) || !File.Exists(result.Data))
        {
            return (video, string.Empty);
        }

        return (video, result.Data);
    }

    public async Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        EnsureApiKey();

        var search = _youTubeService.Videos.List("snippet");
        search.Id = id;
        var response = await search.ExecuteAsync(cancellationToken)
                                   .ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault()
                   ?? throw new InvalidOperationException($"YouTube video '{id}' was not found.");
        var snippet = item.Snippet
                      ?? throw new InvalidOperationException($"YouTube video '{id}' has no metadata.");

        return new YoutubeVideo
        {
            Title = snippet.Title ?? string.Empty,
            Url = _baseVideoUrl + item.Id,
            ImgUrl = snippet.Thumbnails?.Medium?.Url ?? string.Empty,
            Id = item.Id,
            ChannelTitle = snippet.ChannelTitle ?? string.Empty
        };
    }

    public async Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        EnsureApiKey();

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

        var result = await _youtubeDL
            .RunVideoDataFetch(_basePlaylistUrl + Uri.EscapeDataString(playlistId), cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success || result.Data?.Entries is null)
        {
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

    private async Task CleanupFailedDownloadAsync(Task<RunResult<string>> downloadTask)
    {
        try
        {
            var result = await downloadTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Data) && File.Exists(result.Data))
            {
                File.Delete(result.Data);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Aborted YouTube audio download cleanup.");
        }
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
