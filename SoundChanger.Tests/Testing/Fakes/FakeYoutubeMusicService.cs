using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeYoutubeMusicService : IYoutubeMusicService
{
    public Dictionary<string, (IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> LikedPages { get; } =
        new(StringComparer.Ordinal);

    public Dictionary<string, YoutubeTrack> DetailsById { get; } = new(StringComparer.Ordinal);

    public Func<string, CancellationToken, Task<(IReadOnlyList<YoutubeTrack>, string?)>>? OnSearch { get; set; }

    public Func<int, string?, CancellationToken, Task<(IReadOnlyList<YoutubeTrack>, string?)>>? OnGetLikedTracks { get; set; }

    public int GetLikedTracksCalls { get; private set; }

    public Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<YoutubeTrack>>([]);

    public Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
        string query,
        int maxResults = 25,
        string? pageToken = null,
        CancellationToken cancellationToken = default) =>
        OnSearch is not null
            ? OnSearch(query, cancellationToken)
            : Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(([], null));

    public Task<IReadOnlyList<YoutubeTrack>> GetTracksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<YoutubeTrack> result = ids
            .Where(id => DetailsById.ContainsKey(id))
            .Select(id => DetailsById[id])
            .ToList();
        return Task.FromResult(result);
    }

    public Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken cancellationToken = default)
    {
        GetLikedTracksCalls++;

        if (OnGetLikedTracks is not null)
        {
            return OnGetLikedTracks(maxResults, pageToken, cancellationToken);
        }

        var key = pageToken ?? string.Empty;
        if (LikedPages.TryGetValue(key, out var page))
        {
            return Task.FromResult(page);
        }

        return Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(([], null));
    }
}
