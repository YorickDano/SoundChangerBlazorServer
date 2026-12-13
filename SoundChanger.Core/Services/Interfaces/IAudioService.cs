using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

/// <summary>
/// Thread-safe in-memory audio library managing loaded and processed tracks
/// for a single user or guest workspace.
/// </summary>
public interface IAudioService
{
    event Action? LibraryChanged;

    string WorkspaceRootPath { get; }

    bool HasTracks { get; }

    AudioFile? GetCurrentTrack();

    AudioFile? TryGetById(int id);

    IReadOnlyList<AudioFile> GetTracks();

    bool CanSelectPreviousTrack();

    void SelectTrack(int id);

    void SelectPreviousTrack();

    void DeleteTrack(int id);

    long GetTotalSizeBytes();

    AudioFile AddTrack(AudioFile track);

    void ImportTracks(IEnumerable<AudioFile> tracks, AudioFile? preferredCurrent = null);

    Task<bool> LoadYoutubeVideoAsync(string videoId, CancellationToken cancellationToken = default);

    Task ApplyEffectsAsync(int sourceId, AudioEffectsSettings settings, CancellationToken cancellationToken = default);

    Task<AudioFile> ConvertCurrentToMp3Async(CancellationToken cancellationToken = default);

    Task<AudioFile> ConvertToMp3Async(int sourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the original (unprocessed) track for <paramref name="videoId"/>
    /// is already loaded and present on disk in this workspace.
    /// </summary>
    bool HasLoadedVideo(string videoId);

    /// <summary>
    /// Returns true when downloading the target track as MP3 will require
    /// running FFmpeg conversion (i.e. it is neither already MP3 nor cached).
    /// </summary>
    bool NeedsMp3Conversion(int? sourceId = null);

    /// <summary>
    /// Returns normalized full file paths currently referenced by the workspace
    /// library or converted MP3 cache, so storage cleanup never deletes them.
    /// </summary>
    IReadOnlySet<string> GetReferencedPaths();
}
