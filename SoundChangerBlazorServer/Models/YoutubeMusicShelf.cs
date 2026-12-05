using SoundChanger.Core.Models;

namespace SoundChangerBlazorServer.Models;

/// <summary>
/// One horizontally scrolling row on the YouTube Music home page.
/// </summary>
public sealed class YoutubeMusicShelf
{
    public string Key { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string? Kicker { get; init; }

    public string? Subtitle { get; init; }

    public IReadOnlyList<YoutubeTrack> Tracks { get; init; } = Array.Empty<YoutubeTrack>();

    /// <summary>
    /// When set, the shelf shows a button that loads more tracks. Used by the
    /// liked-tracks shelf, which is paged through the YouTube API.
    /// </summary>
    public bool CanLoadMore { get; init; }
}
