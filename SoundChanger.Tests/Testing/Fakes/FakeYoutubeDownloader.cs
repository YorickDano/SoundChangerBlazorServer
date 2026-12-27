using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

/// <summary>
/// Configurable in-memory test double for <see cref="IYoutubeDownloader"/>.
/// </summary>
internal sealed class FakeYoutubeDownloader : IYoutubeDownloader
{
    private int _downloadCalls;
    private int _getVideoCalls;
    private int _searchCalls;
    private int _playlistCalls;

    public int DownloadCalls => Volatile.Read(ref _downloadCalls);
    public int GetVideoCalls => Volatile.Read(ref _getVideoCalls);
    public int SearchCalls => Volatile.Read(ref _searchCalls);
    public int PlaylistCalls => Volatile.Read(ref _playlistCalls);

    public string? LastVideoId { get; private set; }
    public string? LastOutputDirectory { get; private set; }
    public string? LastSearchQuery { get; private set; }

    public (YoutubeVideo Video, string FilePath) DownloadResult { get; set; } = (new YoutubeVideo(), string.Empty);
    public YoutubeVideo? VideoResult { get; set; }
    public IReadOnlyList<YoutubeVideo> SearchResults { get; set; } = [];
    public YoutubePlaylist PlaylistResult { get; set; } = new();

    public Func<string, string, CancellationToken, Task<(YoutubeVideo Video, string FilePath)>>? OnDownload { get; set; }
    public Func<string, string, IProgress<AudioJobProgress>?, CancellationToken, Task<(YoutubeVideo Video, string FilePath)>>? OnDownloadWithProgress { get; set; }
    public Func<string, CancellationToken, Task<YoutubeVideo?>>? OnGetVideo { get; set; }
    public Func<string, CancellationToken, Task<IReadOnlyList<YoutubeVideo>>>? OnSearch { get; set; }
    public Func<string, CancellationToken, Task<YoutubePlaylist>>? OnGetPlaylist { get; set; }

    public static FakeYoutubeDownloader BlockingSearch(Task<IReadOnlyList<YoutubeVideo>> searchTask) =>
        new() { OnSearch = (_, _) => searchTask };

    public static FakeYoutubeDownloader OversizedDownload(int fileSizeBytes, string title = "Big Track") =>
        new()
        {
            OnDownload = (videoId, outputDirectory, _) =>
            {
                Directory.CreateDirectory(outputDirectory);
                var path = Path.Combine(outputDirectory, $"{videoId}.mp3");
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.SetLength(fileSizeBytes);
                }

                return Task.FromResult((new YoutubeVideo { Id = videoId, Title = title }, path));
            }
        };

    public FakeYoutubeDownloader WithDownloadResult(YoutubeVideo video, string filePath)
    {
        DownloadResult = (video, filePath);
        OnDownload = (_, outputDirectory, _) =>
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return Task.FromResult((video, filePath));
            }

            var stagedPath = Path.Combine(outputDirectory, Path.GetFileName(filePath));
            File.Copy(filePath, stagedPath, overwrite: true);
            return Task.FromResult((video, stagedPath));
        };
        return this;
    }

    public Task<(YoutubeVideo Video, string FilePath)> DownloadAudioAsync(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null)
    {
        Interlocked.Increment(ref _downloadCalls);
        LastVideoId = videoId;
        LastOutputDirectory = outputDirectory;

        if (OnDownloadWithProgress is not null)
        {
            return OnDownloadWithProgress(videoId, outputDirectory, progress, cancellationToken);
        }

        return OnDownload is not null
            ? OnDownload(videoId, outputDirectory, cancellationToken)
            : Task.FromResult(DownloadResult);
    }

    public Task<YoutubeVideo?> GetVideoAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _getVideoCalls);
        LastVideoId = videoId;

        return OnGetVideo is not null
            ? OnGetVideo(videoId, cancellationToken)
            : Task.FromResult(VideoResult);
    }

    public Task<IReadOnlyList<YoutubeVideo>> SearchVideosAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _searchCalls);
        LastSearchQuery = query;

        return OnSearch is not null
            ? OnSearch(query, cancellationToken)
            : Task.FromResult(SearchResults);
    }

    public Task<YoutubePlaylist> GetPlaylistAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _playlistCalls);
        return OnGetPlaylist is not null
            ? OnGetPlaylist(query, cancellationToken)
            : Task.FromResult(PlaylistResult);
    }
}
