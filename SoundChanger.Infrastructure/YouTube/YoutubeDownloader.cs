using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using System.Runtime.InteropServices;
using YoutubeDLSharp;
using YoutubeDLSharp.Options;

namespace SoundChanger.Infrastructure.YouTube;

public class YoutubeDownloader : IYoutubeDownloader
{
    private readonly YouTubeService _youTubeService;
    private readonly YoutubeDL _youtubeDL;
    private readonly string _apiKey;
    private readonly string _baseVideoUrl;
    private readonly string _basePlaylistUrl;

    public YoutubeDownloader(AudioStorageOptions storageOptions,
                             IOptions<YoutubeApiSettings> youtubeApiSettings,
                             IOptions<YoutubeDownloaderSettings> youtubeDownloadSettings)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);

        _apiKey = youtubeApiSettings.Value.ApiKey;
        _youTubeService = new YouTubeService(new BaseClientService.Initializer
        {
            ApiKey = _apiKey,
            ApplicationName = "YouTubeMusicApp"
        });
        _baseVideoUrl = youtubeDownloadSettings.Value.BaseVideoUrl;
        _basePlaylistUrl = youtubeDownloadSettings.Value.BasePlaylistUrl;

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        _youtubeDL = new YoutubeDL
        {
            // The bundled Windows binaries are unusable on Linux, where the
            // Docker image installs both tools globally on PATH.
            YoutubeDLPath = isWindows ? Path.Combine(storageOptions.RootPath, "yt-dlp.exe") : "yt-dlp",
            FFmpegPath = isWindows ? Path.Combine(storageOptions.RootPath, "ffmpeg.exe") : "ffmpeg",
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
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var videoTask = GetVideo(videoId, cancellationToken);
        var downloadTask = _youtubeDL.RunAudioDownload(
            _baseVideoUrl + videoId, audioFormat, cancellationToken);

        await Task.WhenAll(videoTask, downloadTask);

        var video = await videoTask;
        var result = await downloadTask;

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

    public async Task<IEnumerable<YoutubeVideo>> GetVideosAsync(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        EnsureApiKey();

        var search = _youTubeService.Search.List("snippet");
        search.Q = query;
        search.Type = "video";
        search.MaxResults = 10;

        var response = await search.ExecuteAsync();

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

    public async Task<YoutubePlaylist> GetPlaylistAsync(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        EnsureApiKey();

        var playlistId = YoutubeUrlParser.ExtractPlaylistId(query);

        if (string.IsNullOrEmpty(playlistId))
        {
            var searchListResponse = await GetSearchRequest(query).ExecuteAsync();
            playlistId = searchListResponse.Items?
                .FirstOrDefault(x => !string.IsNullOrEmpty(x.Id?.PlaylistId))?
                .Id.PlaylistId;
        }

        if (string.IsNullOrEmpty(playlistId))
        {
            throw new InvalidOperationException($"YouTube playlist '{query}' was not found.");
        }

        var result = await _youtubeDL.RunVideoDataFetch(_basePlaylistUrl + playlistId);

        if (!result.Success || result.Data?.Entries is null)
        {
            throw new InvalidOperationException($"Could not load YouTube playlist '{query}'.");
        }

        return new YoutubePlaylist
        {
            Id = playlistId,
            Url = _basePlaylistUrl + playlistId,
            Videos = result.Data.Entries
                .Where(x => !string.IsNullOrEmpty(x.ID))
                .Select(x => new YoutubeVideo
                {
                    Id = x.ID,
                    Title = x.Title ?? string.Empty,
                    Url = x.Url ?? _baseVideoUrl + x.ID,
                    ImgUrl = x.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty
                })
                .ToList()
        };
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
