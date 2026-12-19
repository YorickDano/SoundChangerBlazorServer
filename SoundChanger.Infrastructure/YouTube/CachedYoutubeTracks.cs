namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Per-user cached snapshot of liked YouTube Music tracks and pagination cursor.
/// </summary>
public sealed class CachedYoutubeTracks
{
    public string? NextPageToken { get; set; }
    public List<YoutubeTrack> Tracks { get; set; } = [];
}
