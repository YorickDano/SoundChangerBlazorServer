using SoundChanger.Infrastructure.YouTube;

namespace SoundChangerBlazorServer.Models;

/// <summary>
/// One horizontally scrolling row on the YouTube Music home page.
/// </summary>
public sealed class YoutubeMusicShelf
{
    private readonly List<YoutubeTrack> _tracks = [];

    public string Key { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string? Kicker { get; init; }

    public string? Subtitle { get; set; }

    public string? EmptyMessage { get; init; }

    public IReadOnlyList<YoutubeTrack> Tracks
    {
        get => _tracks;
        init
        {
            _tracks.Clear();
            if (value is not null)
            {
                _tracks.AddRange(value);
            }
        }
    }

    /// <summary>
    /// When set, the shelf shows a button that loads more tracks. Used by the
    /// liked-tracks shelf, which is paged through the YouTube API.
    /// </summary>
    public bool CanLoadMore { get; set; }

    public void AppendTracks(IEnumerable<YoutubeTrack> tracks, bool canLoadMore, string? subtitle = null)
    {
        _tracks.AddRange(tracks);
        CanLoadMore = canLoadMore;
        if (subtitle is not null)
        {
            Subtitle = subtitle;
        }
    }
}
