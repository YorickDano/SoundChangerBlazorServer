using Microsoft.Extensions.Logging;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;

namespace SoundChanger.Infrastructure.YouTube;

public sealed class YoutubeDownloader : IYoutubeDownloader
{
    private readonly IYoutubeCatalog _catalog;
    private readonly AudioLimitsOptions _limits;
    private readonly string _ffmpegPath;
    private readonly IYtDlpRunner _ytDlp;
    private readonly YoutubeThumbnailFetcher? _thumbnailFetcher;
    private readonly ILogger<YoutubeDownloader> _logger;

    public YoutubeDownloader(
        IYoutubeCatalog catalog,
        AudioLimitsOptions limits,
        ExternalToolsOptions externalTools,
        IYtDlpRunner ytDlp,
        ILogger<YoutubeDownloader> logger,
        YoutubeThumbnailFetcher? thumbnailFetcher = null)
    {
        ArgumentNullException.ThrowIfNull(externalTools);

        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _ytDlp = ytDlp ?? throw new ArgumentNullException(nameof(ytDlp));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _thumbnailFetcher = thumbnailFetcher;

        _ffmpegPath = externalTools.ToolPath("ffmpeg");
    }

    public async Task<(YoutubeTrack Track, string FilePath)> DownloadAudioAsync(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null)
    {
        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        if (!Directory.Exists(outputDirectory))
        {
            throw new ArgumentException("Output directory must exist.", nameof(outputDirectory));
        }

        progress?.Report(new AudioJobProgress(null, null, AudioJobStages.FetchingMetadata));

        // Check metadata first so long videos and live streams are rejected
        // before yt-dlp spends bandwidth, CPU, and workspace quota on them.
        var track = await _catalog.GetVideoAsync(videoId, cancellationToken).ConfigureAwait(false)
            ?? throw new UserFacingException("This YouTube video is unavailable.");
        YoutubeDownloadPolicy.EnsureDownloadAllowed(
            track.Duration ?? TimeSpan.Zero,
            track.LiveBroadcastContent,
            _limits);

        progress?.Report(new AudioJobProgress(0, null, AudioJobStages.Downloading));
        Action<string>? onProgressLine = progress is null
            ? null
            : line =>
            {
                if (YtDlpProgressParser.TryParse(line, out var parsed))
                {
                    progress.Report(parsed);
                }
            };

        var result = await _ytDlp.RunAsync(
            YoutubeDownloadPolicy.BuildDownloadArguments(_limits, videoId, _ffmpegPath),
            outputDirectory,
            cancellationToken,
            onProgressLine).ConfigureAwait(false);

        var downloadedPath = TryGetPrintedFilePath(result.StandardOutput, outputDirectory);
        if (result.ExitCode != 0 || downloadedPath is null)
        {
            _logger.LogWarning(
                "yt-dlp failed to download YouTube video '{VideoId}' (exit {ExitCode}, stderr: {ErrorSummary})",
                videoId,
                result.ExitCode,
                result.ErrorSummary);
            throw new UserFacingException("Could not download this track. It may be unavailable or blocked by YouTube.");
        }

        return (track, downloadedPath);
    }

    public Task<CoverArt?> TryFetchThumbnailAsync(
        string? thumbnailUrl,
        CancellationToken cancellationToken = default) =>
        _thumbnailFetcher is null
            ? Task.FromResult<CoverArt?>(null)
            : _thumbnailFetcher.TryFetchAsync(thumbnailUrl, cancellationToken);

    internal static string? TryGetPrintedFilePath(string stdout, string workDir)
    {
        if (string.IsNullOrWhiteSpace(stdout) || string.IsNullOrWhiteSpace(workDir))
        {
            return null;
        }

        string? lastLine = null;
        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length > 0)
            {
                lastLine = trimmed;
            }
        }

        if (lastLine is null)
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(lastLine, workDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return WorkspacePathGuard.IsWithinRoot(workDir, fullPath) && File.Exists(fullPath)
            ? fullPath
            : null;
    }
}
