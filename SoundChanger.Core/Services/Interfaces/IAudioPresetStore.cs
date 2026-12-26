using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

/// <summary>
/// Persistent per-user store for custom Studio audio presets (signed-in users).
/// </summary>
public interface IAudioPresetStore
{
    Task<IReadOnlyList<AudioPreset>> ListAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<AudioPreset> SaveAsync(
        string userId,
        string name,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        string userId,
        string presetId,
        CancellationToken cancellationToken = default);
}
