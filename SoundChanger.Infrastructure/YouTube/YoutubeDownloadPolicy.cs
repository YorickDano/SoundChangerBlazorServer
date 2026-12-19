using System.Xml;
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
    public static OptionSet BuildPlaylistOptions(AudioLimitsOptions? limits = null)
    {
        var effectiveLimits = limits ?? new AudioLimitsOptions();
        return new OptionSet
        {
            SocketTimeout = DefaultSocketTimeoutSeconds,
            PlaylistItems = $"1:{Math.Max(1, effectiveLimits.MaxPlaylistItems)}",
            IgnoreConfig = true
        };
    }

    /// <summary>
    /// Parses an ISO 8601 duration such as <c>PT4M13S</c>; returns
    /// <see cref="TimeSpan.Zero"/> for missing or malformed values.
    /// </summary>
    public static TimeSpan ParseIsoDuration(string? isoDuration)
    {
        if (string.IsNullOrWhiteSpace(isoDuration))
        {
            return TimeSpan.Zero;
        }

        try
        {
            return XmlConvert.ToTimeSpan(isoDuration);
        }
        catch (FormatException)
        {
            return TimeSpan.Zero;
        }
        catch (OverflowException)
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Throws <see cref="AudioLimitExceededException"/> for live or upcoming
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
            throw new AudioLimitExceededException("Live streams and premieres cannot be downloaded.");
        }

        if (duration <= TimeSpan.Zero)
        {
            throw new AudioLimitExceededException("This video has no known duration and cannot be downloaded.");
        }

        if (duration > limits.MaxTrackDuration)
        {
            throw AudioLimitExceededException.TrackTooLong(duration, limits.MaxTrackDuration);
        }
    }
}
