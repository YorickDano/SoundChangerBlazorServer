namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Parses YouTube playlist references without calling the API.
/// </summary>
public static class YoutubeUrlParser
{
    public static string? ExtractPlaylistId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        input = input.Trim();

        if (input.StartsWith("list=", StringComparison.OrdinalIgnoreCase))
        {
            return CleanPlaylistId(input["list=".Length..]);
        }

        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)
            || !IsYoutubeHttpUri(uri))
        {
            return null;
        }

        foreach (var pair in uri.Query.TrimStart('?')
                            .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);

            if (parts.Length == 2
                && parts[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                return CleanPlaylistId(Uri.UnescapeDataString(parts[1]));
            }
        }

        return null;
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
               || host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase);
    }

    private static string? CleanPlaylistId(string value)
    {
        // A pasted `list=ID&si=...` fragment should only keep the ID.
        var id = value.Split('&', 2)[0].Trim();
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }
}
