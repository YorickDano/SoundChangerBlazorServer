using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Enums;

namespace SoundChanger.Core.Services.Interfaces;

/// <summary>
/// Thread-safe in-memory audio library managing loaded and processed tracks
/// for a single user or guest workspace.
/// </summary>
public interface IAudioService
{
    event Action? LibraryChanged;

    string WorkspaceRootPath { get; }

    bool Any();

    AudioFile GetCurrentFile();

    AudioFile? TryGetById(int id);

    IReadOnlyList<AudioFile> GetList();

    bool CanReturnToPrevious();

    void ReturnTo(int id);

    void ReturnToPrevious();

    void UpdateCurrentToLast();

    void Delete(int id);

    double GetAllSize(SizeType type = SizeType.Megabyte);

    void AddAudio(AudioFile audio);

    void ImportFiles(IEnumerable<AudioFile> files, AudioFile? preferredCurrent = null);

    Task<bool> LoadAudio(string videoId, CancellationToken cancellationToken = default);

    Task ChangeSound(AudioFileChangeSettings settings, CancellationToken cancellationToken = default);

    Task ChangeSound(int sourceId, AudioFileChangeSettings settings, CancellationToken cancellationToken = default);

    Task<AudioFile> ConvertCurrentToMp3(CancellationToken cancellationToken = default);

    Task<AudioFile> ConvertToMp3(int sourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the original (unmodified) track for <paramref name="videoId"/>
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
    IReadOnlyCollection<string> GetReferencedPaths();
}
