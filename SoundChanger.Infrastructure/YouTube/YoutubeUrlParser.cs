namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Parses YouTube playlist references without calling the API.
/// </summary>
public static class YoutubeUrlParser
{
    public static string? ExtractPlaylistId(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        query = query.Trim();

        if (query.StartsWith("list=", StringComparison.OrdinalIgnoreCase))
        {
            return CleanPlaylistId(query["list=".Length..]);
        }

        if (!Uri.TryCreate(query, UriKind.Absolute, out var uri))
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

    private static string? CleanPlaylistId(string value)
    {
        // A pasted `list=ID&si=...` fragment should only keep the ID.
        var id = value.Split('&', 2)[0].Trim();
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }
}
