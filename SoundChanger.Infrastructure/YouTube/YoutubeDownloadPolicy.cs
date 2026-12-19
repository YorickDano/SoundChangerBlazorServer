using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using YoutubeDLSharp.Options;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Decides whether a YouTube video may be downloaded, based on metadata from
/// the Data API, and builds belt-and-braces yt-dlp download options so limits
/// are enforced even when upstream metadata is missing or stale.
/// </summary>
public static class YoutubeDownloadPolicy
{
    public const int DefaultSocketTimeoutSeconds = 30;

    /// <summary>
    /// Builds per-download yt-dlp <see cref="OptionSet"/> overrides enforcing
    /// file size, duration, non-live, single-video, and socket timeout limits.
    /// </summary>
    public static OptionSet BuildDownloadOptions(AudioLimitsOptions limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var maxFilesizeMb = Math.Max(1, (long)Math.Ceiling(limits.MaxDownloadBytes / (1024.0 * 1024.0)));
        var maxDurationSeconds = Math.Max(1, (int)Math.Floor(limits.MaxTrackDuration.TotalSeconds));

        return new OptionSet
        {
            MaxFilesize = $"{maxFilesizeMb}M",
            MatchFilters = $"duration <=? {maxDurationSeconds} & !is_live",
            NoPlaylist = true,
            SocketTimeout = DefaultSocketTimeoutSeconds,
            IgnoreConfig = true
        };
    }

    /// <summary>
    /// Builds yt-dlp <see cref="OptionSet"/> overrides for playlist metadata fetches.
    /// </summary>
    public static OptionSet BuildPlaylistOptions(AudioLimitsOptions limits)
    {
        ArgumentNullException.ThrowIfNull(limits);

        return new OptionSet
        {
            SocketTimeout = DefaultSocketTimeoutSeconds,
            PlaylistItems = $"1:{Math.Max(1, limits.MaxPlaylistItems)}",
            IgnoreConfig = true
        };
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
