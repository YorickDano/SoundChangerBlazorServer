using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeAudioPresetStore : IAudioPresetStore
{
    private readonly Dictionary<string, List<AudioPreset>> _byUser = new(StringComparer.Ordinal);

    public int ListCalls { get; private set; }
    public int SaveCalls { get; private set; }
    public int DeleteCalls { get; private set; }

    public Task<IReadOnlyList<AudioPreset>> ListAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ListCalls++;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<AudioPreset>>(
            _byUser.TryGetValue(userId, out var list) ? [.. list] : []);
    }

    public Task<AudioPreset> SaveAsync(
        string userId,
        string name,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default)
    {
        SaveCalls++;
        cancellationToken.ThrowIfCancellationRequested();

        if (!AudioPreset.TryNormalizeName(name, out var normalizedName, out var error))
        {
            throw new UserFacingException(error);
        }

        if (!_byUser.TryGetValue(userId, out var list))
        {
            list = [];
            _byUser[userId] = list;
        }

        var existingIndex = list.FindIndex(p => string.Equals(p.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (existingIndex < 0 && list.Count >= AudioPreset.MaxUserPresets)
        {
            throw new UserFacingException(AudioPreset.MaxPresetsReachedMessage);
        }

        var id = existingIndex >= 0 ? list[existingIndex].Id : Guid.NewGuid().ToString("N");
        var saved = AudioPreset.FromSettings(id, normalizedName, settings);
        _byUser[userId] = AudioPreset.Upsert(list, saved);
        return Task.FromResult(saved);
    }

    public Task<bool> DeleteAsync(
        string userId,
        string presetId,
        CancellationToken cancellationToken = default)
    {
        DeleteCalls++;
        cancellationToken.ThrowIfCancellationRequested();

        if (!_byUser.TryGetValue(userId, out var list))
        {
            return Task.FromResult(false);
        }

        var removed = list.RemoveAll(p => string.Equals(p.Id, presetId, StringComparison.Ordinal)) > 0;
        return Task.FromResult(removed);
    }
}
