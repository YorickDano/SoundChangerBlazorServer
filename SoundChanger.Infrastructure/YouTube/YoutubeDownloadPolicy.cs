using System.Xml;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Decides whether a YouTube video may be downloaded, based on metadata from
/// the Data API, before yt-dlp spends bandwidth, CPU, and disk on it.
/// </summary>
public static class YoutubeDownloadPolicy
{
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
