namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Read-only YouTube Music catalogue access. Public endpoints use the application
/// API key only (never attaching user OAuth tokens, so shared caches remain tenant-safe);
/// liked tracks require the caller's OAuth token.
/// </summary>
public interface IYoutubeMusicService
{
    Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
        string query,
        int maxResults = 25,
        string? pageToken = null,
        CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string userId,
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken cancellationToken = default);
}
