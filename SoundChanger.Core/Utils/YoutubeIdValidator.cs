using System.Text.RegularExpressions;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Validates YouTube video identifiers so external tool invocations and route
/// parameters reject malformed or unsafe inputs early.
/// </summary>
public static partial class YoutubeIdValidator
{
    public static bool IsValidVideoId(string? videoId) =>
        !string.IsNullOrWhiteSpace(videoId) && VideoIdRegex().IsMatch(videoId);

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdRegex();
}
