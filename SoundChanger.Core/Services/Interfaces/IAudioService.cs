using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Enums;

namespace SoundChanger.Core.Services.Interfaces;

/// <summary>
/// Thread-safe in-memory audio library managing loaded and processed tracks.
/// </summary>
public interface IAudioService
{
    event Action? LibraryChanged;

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

    Task<bool> LoadAudio(string videoId, CancellationToken cancellationToken = default);

    Task ChangeSound(AudioFileChangeSettings settings, CancellationToken cancellationToken = default);

    Task<AudioFile> ConvertCurrentToMp3(CancellationToken cancellationToken = default);
}
