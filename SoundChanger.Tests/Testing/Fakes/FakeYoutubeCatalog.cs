using SoundChanger.Core.Models;
using SoundChanger.Infrastructure.YouTube;

namespace SoundChanger.Tests.Testing.Fakes;

/// <summary>
/// Configurable in-memory test double for <see cref="IYoutubeCatalog"/>.
/// </summary>
internal sealed class FakeYoutubeCatalog : IYoutubeCatalog
{
    private int _getVideoCalls;
    private int _searchCalls;
    private int _playlistCalls;
    private int _channelCalls;
    private int _likedCalls;

    public int GetVideoCalls => Volatile.Read(ref _getVideoCalls);
    public int SearchCalls => Volatile.Read(ref _searchCalls);
    public int PlaylistCalls => Volatile.Read(ref _playlistCalls);
    public int ChannelCalls => Volatile.Read(ref _channelCalls);
    public int GetLikedTracksCalls => Volatile.Read(ref _likedCalls);

    public string? LastVideoId { get; private set; }
    public string? LastSearchQuery { get; private set; }
    public YoutubeSearchScope? LastSearchScope { get; private set; }
    public string? LastLikedUserId { get; private set; }

    public YoutubeTrack? VideoResult { get; set; }
    public IReadOnlyList<YoutubeTrack> SearchResults { get; set; } = [];
    public IReadOnlyList<YoutubeTrack> PlaylistTracks { get; set; } = [];
    public Dictionary<string, (IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> LikedPages { get; } =
        new(StringComparer.Ordinal);

    public Func<string, CancellationToken, Task<YoutubeTrack?>>? OnGetVideo { get; set; }
    public Func<string, YoutubeSearchScope, string?, CancellationToken, Task<(IReadOnlyList<YoutubeTrack>, string?)>>? OnSearch { get; set; }
    public Func<string, CancellationToken, Task<IReadOnlyList<YoutubeTrack>>>? OnGetPlaylistTracks { get; set; }
    public Func<string, int, CancellationToken, Task<IReadOnlyList<YoutubeTrack>>>? OnGetChannelTracks { get; set; }
    public Func<int, string?, CancellationToken, Task<(IReadOnlyList<YoutubeTrack>, string?)>>? OnGetLikedTracks { get; set; }

    public Task<YoutubeTrack?> GetVideoAsync(string videoId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _getVideoCalls);
        LastVideoId = videoId;

        return OnGetVideo is not null
            ? OnGetVideo(videoId, ct)
            : Task.FromResult(VideoResult);
    }

    public Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchAsync(
        string queryOrUrl,
        YoutubeSearchScope scope,
        string? pageToken = null,
        CancellationToken ct = default)
    {
        Interlocked.Increment(ref _searchCalls);
        LastSearchQuery = queryOrUrl;
        LastSearchScope = scope;

        return OnSearch is not null
            ? OnSearch(queryOrUrl, scope, pageToken, ct)
            : Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>((SearchResults, null));
    }

    public Task<IReadOnlyList<YoutubeTrack>> GetPlaylistTracksAsync(
        string playlistUrlOrQuery,
        CancellationToken ct = default)
    {
        Interlocked.Increment(ref _playlistCalls);
        return OnGetPlaylistTracks is not null
            ? OnGetPlaylistTracks(playlistUrlOrQuery, ct)
            : Task.FromResult(PlaylistTracks);
    }

    public Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
        string channelId,
        int maxResults = 20,
        CancellationToken ct = default)
    {
        Interlocked.Increment(ref _channelCalls);
        return OnGetChannelTracks is not null
            ? OnGetChannelTracks(channelId, maxResults, ct)
            : Task.FromResult<IReadOnlyList<YoutubeTrack>>([]);
    }

    public Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
        string userId,
        int maxResults = 50,
        string? pageToken = null,
        CancellationToken ct = default)
    {
        Interlocked.Increment(ref _likedCalls);
        LastLikedUserId = userId;

        if (OnGetLikedTracks is not null)
        {
            return OnGetLikedTracks(maxResults, pageToken, ct);
        }

        var key = pageToken ?? string.Empty;
        return LikedPages.TryGetValue(key, out var page)
            ? Task.FromResult(page)
            : Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(([], null));
    }
}
