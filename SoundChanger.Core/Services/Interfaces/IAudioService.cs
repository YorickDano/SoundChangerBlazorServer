using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

/// <summary>
/// Thread-safe audio operations and unified track library facade for a single
/// user or guest workspace. Track selection lives per tab/ViewModel, not here.
/// </summary>
public interface IAudioService
{
    event Action? LibraryChanged;

    bool HasTracks { get; }

    AudioFile? TryGetById(int id);

    /// <summary>Returns user-facing tracks (Original, Effect, Cut) in insertion order.</summary>
    IReadOnlyList<AudioFile> GetTracks();

    /// <summary>Returns tracks matching <paramref name="kind"/>.</summary>
    IReadOnlyList<AudioFile> GetTracks(AudioFileKind kind);

    void DeleteTrack(int id);

    AudioFile AddTrack(AudioFile track);

    IReadOnlyList<AudioFile> ImportTracks(IEnumerable<AudioFile> tracks);

    Task<AudioFile?> LoadYoutubeVideoAsync(string videoId, CancellationToken cancellationToken = default);

    Task<AudioFile> ApplyEffectsAsync(int sourceId, AudioEffectsSettings settings, CancellationToken cancellationToken = default);

    Task<AudioFile> CutAsync(int sourceId, AudioCutSettings settings, CancellationToken cancellationToken = default);

    Task<AudioFile> ConvertToMp3Async(int sourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the original (unprocessed) track for <paramref name="videoId"/>
    /// is already loaded and present on disk in this workspace.
    /// </summary>
    bool HasLoadedVideo(string videoId);

    /// <summary>
    /// Returns true when downloading <paramref name="sourceId"/> as MP3 will require
    /// running FFmpeg conversion (i.e. it is neither already MP3 nor cached).
    /// </summary>
    bool NeedsMp3Conversion(int sourceId);

    /// <summary>
    /// Returns normalized full file paths currently referenced by the workspace
    /// library (including internal converted MP3 cache entries), so storage cleanup
    /// never deletes them.
    /// </summary>
    IReadOnlySet<string> GetReferencedPaths();
}
