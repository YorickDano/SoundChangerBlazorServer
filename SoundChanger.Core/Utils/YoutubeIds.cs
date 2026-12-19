using System.Text.RegularExpressions;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Validates and parses YouTube video and playlist identifiers and URLs without
/// hitting the YouTube Data API.
/// </summary>
public static partial class YoutubeIds
{
    public const string DefaultVideoBaseUrl = "https://www.youtube.com/watch?v=";
    public const string DefaultPlaylistBaseUrl = "https://www.youtube.com/playlist?list=";

    public static bool IsValidVideoId(string? videoId) =>
        !string.IsNullOrWhiteSpace(videoId) && VideoIdRegex().IsMatch(videoId);

    public static bool IsValidPlaylistId(string? playlistId) =>
        !string.IsNullOrWhiteSpace(playlistId) && PlaylistIdRegex().IsMatch(playlistId);

    public static string VideoUrl(string videoId, string? baseUrl = null)
    {
        if (!IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        var prefix = string.IsNullOrWhiteSpace(baseUrl) ? DefaultVideoBaseUrl : baseUrl;
        return prefix + videoId;
    }

    public static string PlaylistUrl(string playlistId, string? baseUrl = null)
    {
        if (!IsValidPlaylistId(playlistId))
        {
            throw new ArgumentException($"'{playlistId}' is not a valid YouTube playlist ID.", nameof(playlistId));
        }

        var prefix = string.IsNullOrWhiteSpace(baseUrl) ? DefaultPlaylistBaseUrl : baseUrl;
        return prefix + playlistId;
    }

    /// <summary>
    /// Extracts a validated 11-character YouTube video ID from a <c>v=...</c> fragment
    /// or a full/scheme-less YouTube URL (<c>watch?v=</c>, <c>youtu.be/</c>,
    /// <c>/shorts/</c>, <c>/embed/</c>, <c>/live/</c>, <c>music.youtube.com</c>).
    /// Does not match arbitrary bare 11-character search terms.
    /// </summary>
    public static bool TryParseVideoId(string? input, out string videoId)
    {
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();

        if (trimmed.StartsWith("v=", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = CleanQueryValue(trimmed["v=".Length..]);
            if (IsValidVideoId(candidate))
            {
                videoId = candidate;
                return true;
            }

            return false;
        }

        if (!TryParseYoutubeUri(trimmed, out var uri))
        {
            return false;
        }

        if (IsShortHost(uri.Host))
        {
            var segments = GetPathSegments(uri);
            if (segments.Length >= 1 && IsValidVideoId(segments[0]))
            {
                videoId = segments[0];
                return true;
            }

            return false;
        }

        if (TryGetQueryParameter(uri, "v", out var queryVideoId)
            && IsValidVideoId(queryVideoId))
        {
            videoId = queryVideoId;
            return true;
        }

        var pathSegments = GetPathSegments(uri);
        if (pathSegments.Length >= 2
            && (pathSegments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase)
                || pathSegments[0].Equals("embed", StringComparison.OrdinalIgnoreCase)
                || pathSegments[0].Equals("live", StringComparison.OrdinalIgnoreCase)
                || pathSegments[0].Equals("v", StringComparison.OrdinalIgnoreCase))
            && IsValidVideoId(pathSegments[1]))
        {
            videoId = pathSegments[1];
            return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts a validated YouTube playlist ID (<c>^[A-Za-z0-9_-]{2,64}$</c>) from a
    /// <c>list=...</c> fragment or a full/scheme-less YouTube URL.
    /// </summary>
    public static bool TryParsePlaylistId(string? input, out string playlistId)
    {
        playlistId = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();

        if (trimmed.StartsWith("list=", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = CleanQueryValue(trimmed["list=".Length..]);
            if (IsValidPlaylistId(candidate))
            {
                playlistId = candidate;
                return true;
            }

            return false;
        }

        if (!TryParseYoutubeUri(trimmed, out var uri))
        {
            return false;
        }

        if (TryGetQueryParameter(uri, "list", out var queryPlaylistId)
            && IsValidPlaylistId(queryPlaylistId))
        {
            playlistId = queryPlaylistId;
            return true;
        }

        return false;
    }

    private static bool TryParseYoutubeUri(string input, out Uri uri)
    {
        uri = null!;

        if (input.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (Uri.TryCreate(input, UriKind.Absolute, out var absoluteUri))
        {
            if (IsYoutubeHttpUri(absoluteUri))
            {
                uri = absoluteUri;
                return true;
            }

            return false;
        }

        // Reject inputs that carry a non-http(s) scheme like javascript: or data:.
        if (input.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (Uri.TryCreate("https://" + input, UriKind.Absolute, out var schemelessUri)
            && IsYoutubeHttpUri(schemelessUri))
        {
            uri = schemelessUri;
            return true;
        }

        return false;
    }

    private static bool IsYoutubeHttpUri(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
               || IsShortHost(host);
    }

    private static bool IsShortHost(string host) =>
        host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
        || host.Equals("www.youtu.be", StringComparison.OrdinalIgnoreCase);

    private static string[] GetPathSegments(Uri uri) =>
        uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool TryGetQueryParameter(Uri uri, string name, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrEmpty(uri.Query))
        {
            return false;
        }

        foreach (var pair in uri.Query.TrimStart('?')
                     .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = CleanQueryValue(Uri.UnescapeDataString(parts[1]));
                return value.Length > 0;
            }
        }

        return false;
    }

    private static string CleanQueryValue(string value)
    {
        // Strip trailing query/fragment delimiters in pasted fragments like `v=ID&t=10#top`.
        var cutIndex = value.IndexOfAny(['&', '#']);
        var trimmed = (cutIndex >= 0 ? value[..cutIndex] : value).Trim();
        return trimmed;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{2,64}$")]
    private static partial Regex PlaylistIdRegex();
}
