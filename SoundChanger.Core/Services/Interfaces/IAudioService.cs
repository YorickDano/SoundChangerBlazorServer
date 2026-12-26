using SoundChanger.Core.Jobs;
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

    int RemainingCoverBytes { get; }

    CoverArt? FindCover(string id);

    AudioFile? TryGetById(int id);

    /// <summary>Returns user-facing tracks (Original, Effect, Cut) in insertion order.</summary>
    IReadOnlyList<AudioFile> GetTracks();

    /// <summary>Returns tracks matching <paramref name="kind"/>.</summary>
    IReadOnlyList<AudioFile> GetTracks(AudioFileKind kind);

    void DeleteTrack(int id);

    AudioFile AddTrack(AudioFile track);

    IReadOnlyList<AudioFile> ImportTracks(IEnumerable<AudioFile> tracks);

    Task<AudioFile?> LoadYoutubeVideoAsync(
        string videoId,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null);

    Task<AudioFile> ApplyEffectsAsync(
        int sourceId,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null);

    Task<AudioFile> CutAsync(
        int sourceId,
        AudioCutSettings settings,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null);

    Task<AudioFile> ConvertToMp3Async(
        int sourceId,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null);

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
}
