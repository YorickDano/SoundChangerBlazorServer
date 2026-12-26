using System.Text.Json;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
    private static readonly JsonSerializerOptions PlaylistJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly YouTubeService _youtubeService;
    private readonly YoutubeSearchCache _searchCache;
    private readonly YoutubeQuotaBudget _quotaBudget;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly YoutubeApiOptions _apiOptions;
    private readonly AudioLimitsOptions _limits;
    private readonly string _ffmpegPath;
    private readonly YtDlpRunner _ytDlp;
    private readonly ILogger<YoutubeDownloader> _logger;

    public YoutubeDownloader(
        IOptions<YoutubeApiOptions> youtubeApiOptions,
        YouTubeService youtubeService,
        YoutubeSearchCache searchCache,
        AudioLimitsOptions limits,
        ExternalToolsOptions externalTools,
        YoutubeQuotaBudget quotaBudget,
        AudioJobScheduler jobScheduler,
        ILogger<YoutubeDownloader> logger)
    {
        ArgumentNullException.ThrowIfNull(youtubeApiOptions);
        ArgumentNullException.ThrowIfNull(externalTools);

        _apiOptions = youtubeApiOptions.Value;
        _youtubeService = youtubeService ?? throw new ArgumentNullException(nameof(youtubeService));
        _searchCache = searchCache ?? throw new ArgumentNullException(nameof(searchCache));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _quotaBudget = quotaBudget ?? throw new ArgumentNullException(nameof(quotaBudget));
        _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var ytDlpPath = externalTools.ResolveYtDlpPath(OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
        _ffmpegPath = externalTools.ResolveFFmpegPath(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        _ytDlp = new YtDlpRunner(ytDlpPath, _logger);
    }

    public async Task<(YoutubeVideo Video, string FilePath)> DownloadAudioAsync(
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

        progress?.Report(new AudioJobProgress(null, null, AudioJobStages.FetchingMetadata));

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
                workDir,
                cancellationToken,
                onProgressLine).ConfigureAwait(false);

            var downloadedPath = TryGetPrintedFilePath(result.StandardOutput, workDir);
            if (result.ExitCode != 0 || downloadedPath is null)
            {
                _logger.LogWarning(
                    "yt-dlp failed to download YouTube video '{VideoId}' (exit {ExitCode}): {ErrorOutput}",
                    videoId,
                    result.ExitCode,
                    FormatErrorOutput(result.StandardError, workDir));
                throw new UserFacingException("Could not download this track. It may be unavailable or blocked by YouTube.");
            }

            var finalPath = callerProvidedStaging
                ? downloadedPath
                : MoveToOutputDirectory(downloadedPath, outputDirectory);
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

        YoutubeApiOptions.EnsureValidSearchQueryLength(trimmedQuery);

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
        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
            .ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault();
        if (item?.Snippet is null || !YoutubeIds.IsValidVideoId(item.Id))
        {
            return new CachedVideoLookup(null);
        }

        return new CachedVideoLookup(new YoutubeVideo
        {
            Title = item.Snippet.Title ?? string.Empty,
            Url = YoutubeIds.VideoUrl(item.Id),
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
        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
            .ConfigureAwait(false);

        var item = response.Items?.FirstOrDefault()
                   ?? throw new UserFacingException("That YouTube video could not be found.");
        var snippet = item.Snippet
                      ?? throw new UserFacingException("That YouTube video has no available metadata.");

        var video = new YoutubeVideo
        {
            Title = snippet.Title ?? string.Empty,
            Url = YoutubeIds.VideoUrl(item.Id),
            ThumbnailUrl = snippet.Thumbnails?.Medium?.Url ?? string.Empty,
            Id = item.Id,
            ChannelTitle = snippet.ChannelTitle ?? string.Empty
        };

        var duration = YoutubeDurationParser.ParseIsoDuration(item.ContentDetails?.Duration);
        return (video, duration, snippet.LiveBroadcastContent);
    }

    private async Task<IReadOnlyList<YoutubeVideo>> ExecuteVideoSearchAsync(
        string query,
        CancellationToken cancellationToken)
    {
        _quotaBudget.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = query;
        request.Type = "video";
        request.MaxResults = 10;

        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
            .ConfigureAwait(false);
        var items = response.Items ?? Enumerable.Empty<SearchResult>();

        return items.Where(x => YoutubeIds.IsValidVideoId(x.Id?.VideoId))
                    .Select(x => new YoutubeVideo
                    {
                        Title = x.Snippet?.Title ?? string.Empty,
                        Url = YoutubeIds.VideoUrl(x.Id.VideoId),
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
        YoutubeApiOptions.EnsureValidSearchQueryLength(trimmed);

        _quotaBudget.EnsureSearchBudgetAndConsume();

        var request = _youtubeService.Search.List("snippet");
        request.Q = trimmed;
        request.Type = "playlist";
        request.MaxResults = 5;

        var response = await request
            .ExecuteMappedAsync(_quotaBudget, _logger, userScoped: false, cancellationToken)
            .ConfigureAwait(false);
        var playlistId = response.Items?
            .FirstOrDefault(x => !string.IsNullOrEmpty(x.Id?.PlaylistId))?
            .Id.PlaylistId;

        return new CachedPlaylistIdLookup(string.IsNullOrEmpty(playlistId) ? null : playlistId);
    }

    private async Task<YoutubePlaylist> FetchPlaylistByIdAsync(
        string playlistId,
        CancellationToken cancellationToken)
    {
        var result = await _jobScheduler.RunUnscopedAsync(
            AudioJobKind.Download,
            ct => AsyncTimeout.RunAsync(
                _limits.DownloadTimeout,
                timeoutCt => _ytDlp.RunAsync(
                    YoutubeDownloadPolicy.BuildPlaylistArguments(_limits, playlistId),
                    Path.GetTempPath(),
                    timeoutCt),
                timeout =>
                {
                    _logger.LogWarning(
                        "yt-dlp timed out trying to fetch YouTube playlist '{PlaylistId}' after {Timeout}.",
                        playlistId,
                        timeout);
                    return UserFacingException.DownloadTimedOut(timeout);
                },
                ct),
            cancellationToken).ConfigureAwait(false);

        var playlist = result.ExitCode == 0
            ? MapPlaylistJson(playlistId, result.StandardOutput, _limits.MaxPlaylistItems)
            : null;
        if (playlist is null)
        {
            _logger.LogWarning(
                "yt-dlp failed to fetch YouTube playlist '{PlaylistId}' (exit {ExitCode}): {ErrorOutput}",
                playlistId,
                result.ExitCode,
                FormatErrorOutput(result.StandardError, Path.GetTempPath()));
            throw new UserFacingException("Could not load that YouTube playlist. It may be private or unavailable.");
        }

        return playlist;
    }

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

    internal static YoutubePlaylist? MapPlaylistJson(string playlistId, string json, int maxItems)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        YtDlpPlaylistJson? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<YtDlpPlaylistJson>(json, PlaylistJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (parsed?.Entries is null)
        {
            return null;
        }

        return new YoutubePlaylist
        {
            Id = playlistId,
            Title = parsed.Title ?? string.Empty,
            Url = YoutubeIds.PlaylistUrl(playlistId),
            ThumbnailUrl = parsed.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty,
            Videos = parsed.Entries
                .Where(x => x is not null && YoutubeIds.IsValidVideoId(x.Id))
                .Take(Math.Max(1, maxItems))
                .Select(x => new YoutubeVideo
                {
                    Id = x.Id!,
                    Title = x.Title ?? string.Empty,
                    Url = YoutubeIds.VideoUrl(x.Id!),
                    ThumbnailUrl = x.Thumbnails?.FirstOrDefault()?.Url ?? string.Empty,
                    ChannelTitle = x.Channel ?? x.Uploader ?? string.Empty
                })
                .ToList()
                .AsReadOnly()
        };
    }

    internal sealed record YtDlpPlaylistJson(
        string? Title,
        IReadOnlyList<YtDlpThumbnailJson>? Thumbnails,
        IReadOnlyList<YtDlpEntryJson>? Entries);

    internal sealed record YtDlpEntryJson(
        string? Id,
        string? Title,
        IReadOnlyList<YtDlpThumbnailJson>? Thumbnails,
        string? Channel,
        string? Uploader);

    internal sealed record YtDlpThumbnailJson(string? Url);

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

    private static string FormatErrorOutput(string stderr, string workDir) =>
        !string.IsNullOrWhiteSpace(stderr)
            ? LogRedaction.SanitizeExternalOutput(LogRedaction.ScrubPaths(stderr.Trim(), workDir))
            : "No error output reported.";
}
