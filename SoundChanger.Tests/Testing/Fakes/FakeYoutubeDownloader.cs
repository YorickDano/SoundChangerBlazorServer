using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

/// <summary>
/// Configurable in-memory test double for <see cref="IYoutubeDownloader"/>,
/// replacing all ad-hoc stub downloaders across the test suite.
/// </summary>
internal sealed class FakeYoutubeDownloader : IYoutubeDownloader
{
    private int _downloadCalls;
    private int _searchCalls;
    private int _playlistCalls;

    public int DownloadCalls => Volatile.Read(ref _downloadCalls);
    public int SearchCalls => Volatile.Read(ref _searchCalls);
    public int PlaylistCalls => Volatile.Read(ref _playlistCalls);

    public string? LastVideoId { get; private set; }
    public string? LastOutputDirectory { get; private set; }
    public string? LastSearchQuery { get; private set; }

    public (YoutubeVideo Video, string Path) DownloadResult { get; set; } = (new YoutubeVideo(), string.Empty);
    public IReadOnlyList<YoutubeVideo> SearchResults { get; set; } = [];
    public YoutubePlaylist PlaylistResult { get; set; } = new();

    public Func<string, string, CancellationToken, Task<(YoutubeVideo Video, string Path)>>? OnDownload { get; set; }
    public Func<string, CancellationToken, Task<YoutubeVideo>>? OnGetVideo { get; set; }
    public Func<string, CancellationToken, Task<IEnumerable<YoutubeVideo>>>? OnSearch { get; set; }
    public Func<string, CancellationToken, Task<YoutubePlaylist>>? OnGetPlaylist { get; set; }

    public static FakeYoutubeDownloader WithBlockingSearch(Task<IEnumerable<YoutubeVideo>> searchTask) =>
        new() { OnSearch = (_, _) => searchTask };

    public static FakeYoutubeDownloader WithOversizedDownload(int fileSizeBytes, string title = "Big Track") =>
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
        return this;
    }

    public Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _downloadCalls);
        LastVideoId = videoId;
        LastOutputDirectory = outputDirectory;

        return OnDownload is not null
            ? OnDownload(videoId, outputDirectory, cancellationToken)
            : Task.FromResult(DownloadResult);
    }

    public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
        OnGetVideo is not null
            ? OnGetVideo(id, cancellationToken)
            : Task.FromResult(new YoutubeVideo { Id = id });

    public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _searchCalls);
        LastSearchQuery = query;

        return OnSearch is not null
            ? OnSearch(query, cancellationToken)
            : Task.FromResult<IEnumerable<YoutubeVideo>>(SearchResults);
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
