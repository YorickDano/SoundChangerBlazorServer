using SoundChanger.Core.Models;

namespace SoundChanger.Infrastructure.YouTube;

public enum YoutubeSearchScope
{
    Video,
    Music
}

/// <summary>
/// YouTube Data API v3 access. Public calls use the server API key only (tenant-safe cache);
/// liked tracks use the given user's OAuth token and are never cached.
/// </summary>
public interface IYoutubeCatalog
{
    Task<YoutubeTrack?> GetVideoAsync(string videoId, CancellationToken ct = default);

    /// <summary>Free text (search.list, 100 units) or a direct video URL/ID (videos.list, 1 unit).</summary>
    Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchAsync(
        string queryOrUrl,
        YoutubeSearchScope scope,
        string? pageToken = null,
        CancellationToken ct = default);

    /// <summary>
    /// Playlist URL/ID (<c>playlistItems.list</c>, or <c>yt-dlp</c> fallback for <c>RD...</c> Mixes)
    /// or free text (<c>search.list</c> type=playlist + playlist fetch).
    /// </summary>
    Task<IReadOnlyList<YoutubeTrack>> GetPlaylistTracksAsync(
        string playlistUrlOrQuery,
        CancellationToken ct = default);

    Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken ct = default);

    Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string userId,
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken ct = default);
}
