using Microsoft.JSInterop;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Scoped Studio preset coordinator that routes signed-in accounts to SQLite
/// (<see cref="IAudioPresetStore"/>) and anonymous guests to atomic browser
/// <c>localStorage</c> operations so multi-tab writes never clobber one another.
/// </summary>
public sealed class StudioPresetService(
    IUserContext userContext,
    IAudioPresetStore? presetStore = null,
    IJSRuntime? jsRuntime = null)
{
    public bool IsSyncedToAccount => TryGetSignedInUserId() is not null;

    public async Task<(bool Succeeded, IReadOnlyList<AudioPreset> Presets)> TryListAsync(
        CancellationToken cancellationToken = default)
    {
        if (TryGetSignedInUserId() is { } userId)
        {
            var presets = await presetStore!.ListAsync(userId, cancellationToken);
            return (true, presets);
        }

        if (jsRuntime is null)
        {
            return (true, []);
        }

        var raw = await jsRuntime.TryInvokeAsync<List<GuestPresetDto>?>(
            "soundChanger.presets.load",
            cancellationToken,
            fallback: null,
            AudioPreset.MaxUserPresets);

        if (raw is null)
        {
            return (false, []);
        }

        return (true, SanitizeGuestPresets(raw));
    }

    public async Task<(AudioPreset Saved, IReadOnlyList<AudioPreset>? UpdatedList)> SaveAsync(
        string name,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!AudioPreset.TryNormalizeName(name, out var normalizedName, out var validationError))
        {
            throw new UserFacingException(validationError);
        }

        var snapshot = settings.Normalized();

        if (TryGetSignedInUserId() is { } userId)
        {
            var saved = await presetStore!.SaveAsync(userId, normalizedName, snapshot, cancellationToken);
            return (saved, null);
        }

        var candidate = AudioPreset.FromSettings(Guid.NewGuid().ToString("N"), normalizedName, snapshot);
        if (jsRuntime is null)
        {
            return (candidate, null);
        }

        var result = await jsRuntime.TryInvokeAsync<GuestPresetMutationResult?>(
            "soundChanger.presets.upsert",
            cancellationToken,
            fallback: null,
            ToGuestDto(candidate),
            AudioPreset.MaxUserPresets);

        if (result is null)
        {
            throw new UserFacingException(
                "Could not save preset in browser storage. Check private browsing or storage permissions.");
        }

        if (string.Equals(result.Status, "limit", StringComparison.Ordinal))
        {
            throw new UserFacingException(AudioPreset.MaxPresetsReachedMessage);
        }

        if (!string.Equals(result.Status, "ok", StringComparison.Ordinal))
        {
            throw new UserFacingException(
                "Could not save preset in browser storage. Check private browsing or storage permissions.");
        }

        var sanitized = SanitizeGuestPresets(result.Presets);
        var persisted = sanitized.FirstOrDefault(p =>
            string.Equals(p.Name, normalizedName, StringComparison.OrdinalIgnoreCase)) ?? candidate;
        return (persisted, sanitized);
    }

    public async Task<IReadOnlyList<AudioPreset>?> DeleteAsync(
        string presetId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(presetId))
        {
            return null;
        }

        if (TryGetSignedInUserId() is { } userId)
        {
            await presetStore!.DeleteAsync(userId, presetId, cancellationToken);
            return null;
        }

        if (jsRuntime is null)
        {
            return null;
        }

        var result = await jsRuntime.TryInvokeAsync<GuestPresetMutationResult?>(
            "soundChanger.presets.remove",
            cancellationToken,
            fallback: null,
            presetId.Trim(),
            AudioPreset.MaxUserPresets);

        if (result is null || !string.Equals(result.Status, "ok", StringComparison.Ordinal))
        {
            throw new UserFacingException(
                "Could not update browser storage. Check private browsing or storage permissions.");
        }

        return SanitizeGuestPresets(result.Presets);
    }

    private string? TryGetSignedInUserId()
    {
        // Snapshot Current once to avoid TOCTOU races with async session revocation.
        var user = userContext.Current;
        return user.IsAuthenticated && !string.IsNullOrWhiteSpace(user.UserId) && presetStore is not null
            ? user.UserId
            : null;
    }

    internal static List<AudioPreset> SanitizeGuestPresets(IReadOnlyList<GuestPresetDto>? raw)
    {
        if (raw is null || raw.Count == 0)
        {
            return [];
        }

        var result = new List<AudioPreset>(Math.Min(raw.Count, AudioPreset.MaxUserPresets));
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in raw)
        {
            if (result.Count >= AudioPreset.MaxUserPresets)
            {
                break;
            }

            if (item is null)
            {
                continue;
            }

            var preset = AudioPreset.TryCreateFromUntrusted(
                item.Id,
                item.Name,
                item.Tempo,
                item.Pitch,
                item.Volume,
                item.BassGainDb,
                item.Quality);

            if (preset is null || !seenNames.Add(preset.Name))
            {
                continue;
            }

            if (!seenIds.Add(preset.Id))
            {
                preset = preset with { Id = Guid.NewGuid().ToString("N") };
                seenIds.Add(preset.Id);
            }

            result.Add(preset);
        }

        return result;
    }

    private static GuestPresetDto ToGuestDto(AudioPreset preset) =>
        new(preset.Id, preset.Name, preset.Tempo, preset.Pitch, preset.Volume, preset.BassGainDb, preset.Quality);

    internal sealed record GuestPresetDto(
        string? Id,
        string? Name,
        double Tempo,
        double Pitch,
        double Volume,
        double BassGainDb,
        double Quality);

    internal sealed record GuestPresetMutationResult(
        string? Status,
        List<GuestPresetDto>? Presets);
}
