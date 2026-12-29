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

    public int DownloadCalls => Volatile.Read(ref _downloadCalls);

    public string? LastVideoId { get; private set; }
    public string? LastOutputDirectory { get; private set; }

    public (YoutubeTrack Track, string FilePath) DownloadResult { get; set; } =
        (new YoutubeTrack { Id = "dQw4w9WgXcQ" }, string.Empty);

    public Func<string, string, CancellationToken, Task<(YoutubeTrack Track, string FilePath)>>? OnDownload { get; set; }
    public Func<string, string, IProgress<AudioJobProgress>?, CancellationToken, Task<(YoutubeTrack Track, string FilePath)>>? OnDownloadWithProgress { get; set; }
    public Func<string?, CancellationToken, Task<CoverArt?>>? OnFetchThumbnail { get; set; }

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

                return Task.FromResult((new YoutubeTrack { Id = videoId, Title = title }, path));
            }
        };

    public FakeYoutubeDownloader WithDownloadResult(YoutubeTrack track, string filePath)
    {
        DownloadResult = (track, filePath);
        OnDownload = (_, outputDirectory, _) =>
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return Task.FromResult((track, filePath));
            }

            var stagedPath = Path.Combine(outputDirectory, Path.GetFileName(filePath));
            File.Copy(filePath, stagedPath, overwrite: true);
            return Task.FromResult((track, stagedPath));
        };
        return this;
    }

    public Task<(YoutubeTrack Track, string FilePath)> DownloadAudioAsync(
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

    public Task<CoverArt?> TryFetchThumbnailAsync(
        string? thumbnailUrl,
        CancellationToken cancellationToken = default) =>
        OnFetchThumbnail is not null
            ? OnFetchThumbnail(thumbnailUrl, cancellationToken)
            : Task.FromResult<CoverArt?>(null);
}
