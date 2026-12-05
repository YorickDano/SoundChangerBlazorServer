using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

/// <summary>
/// Read-only YouTube Music catalogue access. Public endpoints use the API key
/// (and an OAuth token when one is available); liked tracks require OAuth.
/// </summary>
public interface IYoutubeMusicService
{
    Task AuthorizeAsync();

    Task<IReadOnlyList<YoutubeTrack>> GetMostPopularTracksAsync(
        int maxResults = 30,
        string? regionCode = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<YoutubeTrack>> GetNewReleasesAsync(
        int maxResults = 24,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
        string query,
        int maxResults = 25,
        string? pageToken = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<YoutubeTrack>> GetTracksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string? nextPageToken = null,
        int maxResults = 50,
        CancellationToken cancellationToken = default);
}
