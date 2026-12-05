namespace SoundChanger.Core.Models;

/// <summary>
/// Persisted state of the user's liked YouTube Music tracks.
/// </summary>
public sealed class SavedYoutubeTracks
{
    public string? NextPageToken { get; set; }
    public List<YoutubeTrack> Tracks { get; set; } = new();
}
