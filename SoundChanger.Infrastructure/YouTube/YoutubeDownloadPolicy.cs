using System.Globalization;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Decides whether a YouTube video may be downloaded, based on metadata from
/// the Data API, and builds belt-and-braces yt-dlp argument lists so limits
/// are enforced even when upstream metadata is missing or stale.
/// </summary>
public static class YoutubeDownloadPolicy
{
    public const int DefaultSocketTimeoutSeconds = 30;

    /// <summary>
    /// Builds per-download yt-dlp arguments enforcing file size, duration,
    /// non-live, single-video, plugin-disabled, and socket timeout limits.
    /// </summary>
    public static IReadOnlyList<string> BuildDownloadArguments(
        AudioLimitsOptions limits,
        string videoId,
        string? ffmpegLocation)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var maxFilesizeMb = Math.Max(1, (long)Math.Ceiling(limits.MaxDownloadBytes / (1024.0 * 1024.0)));
        var maxDurationSeconds = Math.Max(1, (int)Math.Floor(limits.MaxTrackDuration.TotalSeconds));

        var args = new List<string>(28)
        {
            "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--no-part",
            "--newline", "--progress",
            "--progress-template", YtDlpProgressParser.DownloadTemplate,
            "--progress-template", YtDlpProgressParser.PostProcessTemplate,
            "--socket-timeout", DefaultSocketTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            "--max-filesize", $"{maxFilesizeMb}M",
            "--match-filters", $"duration <=? {maxDurationSeconds} & !is_live",
            "-f", "bestaudio/best", "-x", "--audio-format", "mp3"
        };

        // Pass --ffmpeg-location only for explicit filesystem paths; yt-dlp treats bare
        // command names like "ffmpeg" as relative paths instead of searching PATH.
        if (ExternalToolsOptions.IsExplicitPath(ffmpegLocation))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegLocation!.Trim());
        }

        args.Add("-o");
        args.Add("%(id)s.%(ext)s");
        args.Add("--print");
        args.Add("after_move:filepath");
        args.Add("--");
        args.Add(YoutubeIds.VideoUrl(videoId));

        return args;
    }

    /// <summary>
    /// Builds yt-dlp arguments for playlist metadata fetches.
    /// </summary>
    public static IReadOnlyList<string> BuildPlaylistArguments(
        AudioLimitsOptions limits,
        string playlistId)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);

        return
        [
            "--ignore-config", "--no-plugin-dirs",
            "--socket-timeout", DefaultSocketTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            "--flat-playlist", "--playlist-items", $"1:{Math.Max(1, limits.MaxPlaylistItems)}", "-J",
            "--", YoutubeIds.PlaylistUrl(playlistId)
        ];
    }

    /// <summary>
    /// Throws <see cref="UserFacingException"/> for live or upcoming
    /// broadcasts, videos without a known duration, and videos longer than
    /// <see cref="AudioLimitsOptions.MaxTrackDuration"/>.
    /// </summary>
    public static void EnsureDownloadAllowed(
        TimeSpan duration,
        string? liveBroadcastContent,
        AudioLimitsOptions limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (!string.IsNullOrEmpty(liveBroadcastContent)
            && !string.Equals(liveBroadcastContent, "none", StringComparison.OrdinalIgnoreCase))
        {
            throw new UserFacingException("Live streams and premieres cannot be downloaded.");
        }

        if (duration <= TimeSpan.Zero)
        {
            throw new UserFacingException("This video has no known duration and cannot be downloaded.");
        }

        if (duration > limits.MaxTrackDuration)
        {
            throw UserFacingException.TrackTooLong(duration, limits.MaxTrackDuration);
        }
    }
}
