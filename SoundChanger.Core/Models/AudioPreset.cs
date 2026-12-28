using System.Text;
using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

/// <summary>
/// Named collection of Studio DSP parameters (built-in or user-saved).
/// Output format and bitrate are intentionally excluded so switching presets
/// never alters the user's chosen export settings.
/// </summary>
public sealed record AudioPreset
{
    public const int MaxNameLength = 40;
    public const int MaxIdLength = 64;
    public const int MaxUserPresets = 24;

    public const double FactorMatchEpsilon = 0.00005;
    private const double BassMatchEpsilon = 0.05;

    public static string MaxPresetsReachedMessage =>
        $"You can save up to {MaxUserPresets} custom presets. Delete one first.";

    public required string Id { get; init; }
    public required string Name { get; init; }
    public double Tempo { get; init; } = AudioRanges.DefaultTempo;
    public double Pitch { get; init; } = AudioRanges.DefaultPitch;
    public double Volume { get; init; } = AudioRanges.DefaultVolume;
    public double BassGainDb { get; init; } = AudioRanges.DefaultBassGainDb;
    public double Quality { get; init; } = AudioRanges.DefaultQuality;
    public bool IsBuiltIn { get; init; }

    public static AudioPreset Create(
        string id,
        string name,
        double tempo = AudioRanges.DefaultTempo,
        double pitch = AudioRanges.DefaultPitch,
        double volume = AudioRanges.DefaultVolume,
        double bassGainDb = AudioRanges.DefaultBassGainDb,
        double quality = AudioRanges.DefaultQuality,
        bool isBuiltIn = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!TryNormalizeName(name, out var normalizedName, out var error))
        {
            throw new ArgumentException(error, nameof(name));
        }

        return FromNormalized(
            id.Trim(),
            normalizedName,
            new AudioEffectsSettings
            {
                Tempo = tempo,
                Pitch = pitch,
                Volume = volume,
                BassGainDb = bassGainDb,
                Quality = quality
            },
            isBuiltIn);
    }

    public static AudioPreset FromSettings(
        string id,
        string name,
        AudioEffectsSettings settings,
        bool isBuiltIn = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryNormalizeName(name, out var normalizedName, out var error))
        {
            throw new ArgumentException(error, nameof(name));
        }

        return FromNormalized(id.Trim(), normalizedName, settings, isBuiltIn);
    }

    /// <summary>
    /// Validates and clamps a preset loaded from untrusted storage (such as browser
    /// <c>localStorage</c>), returning <c>null</c> when the name or identifier is unusable.
    /// </summary>
    public static AudioPreset? TryCreateFromUntrusted(
        string? id,
        string? name,
        double tempo,
        double pitch,
        double volume,
        double bassGainDb,
        double quality)
    {
        if (!TryNormalizeName(name, out var normalizedName, out _))
        {
            return null;
        }

        return FromNormalized(
            NormalizeUntrustedId(id),
            normalizedName,
            new AudioEffectsSettings
            {
                Tempo = tempo,
                Pitch = pitch,
                Volume = volume,
                BassGainDb = bassGainDb,
                Quality = quality
            },
            isBuiltIn: false);
    }

    public static List<AudioPreset> Upsert(IReadOnlyList<AudioPreset> existing, AudioPreset saved)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(saved);

        var next = new List<AudioPreset>(Math.Min(existing.Count + 1, MaxUserPresets)) { saved };
        foreach (var preset in existing)
        {
            if (next.Count >= MaxUserPresets)
            {
                break;
            }

            if (!string.Equals(preset.Id, saved.Id, StringComparison.Ordinal)
                && !string.Equals(preset.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
            {
                next.Add(preset);
            }
        }

        return next;
    }

    private static AudioPreset FromNormalized(
        string id,
        string name,
        AudioEffectsSettings normalized,
        bool isBuiltIn) =>
        new()
        {
            Id = id,
            Name = name,
            Tempo = normalized.Tempo,
            Pitch = normalized.Pitch,
            Volume = normalized.Volume,
            BassGainDb = normalized.BassGainDb,
            Quality = normalized.Quality,
            IsBuiltIn = isBuiltIn
        };

    public static bool TryNormalizeName(string? rawName, out string normalizedName, out string error)
    {
        normalizedName = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "Enter a preset name.";
            return false;
        }

        var sb = new StringBuilder(rawName.Length);
        var previousWasSpace = false;

        foreach (var ch in rawName.Trim())
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }

                continue;
            }

            sb.Append(ch);
            previousWasSpace = false;
        }

        var cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0)
        {
            error = "Enter a preset name.";
            return false;
        }

        if (cleaned.Length > MaxNameLength)
        {
            error = $"Preset name must be {MaxNameLength} characters or fewer.";
            return false;
        }

        normalizedName = cleaned;
        return true;
    }

    public AudioEffectsSettings ApplyTo(AudioEffectsSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with
        {
            Tempo = Tempo,
            Pitch = Pitch,
            Volume = Volume,
            BassGainDb = BassGainDb,
            Quality = Quality
        };
    }

    public bool Matches(AudioEffectsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Math.Abs(settings.Tempo - Tempo) <= FactorMatchEpsilon
            && Math.Abs(settings.Pitch - Pitch) <= FactorMatchEpsilon
            && Math.Abs(settings.Volume - Volume) <= FactorMatchEpsilon
            && Math.Abs(settings.BassGainDb - BassGainDb) <= BassMatchEpsilon
            && Math.Abs(settings.Quality - Quality) <= FactorMatchEpsilon;
    }

    private static string NormalizeUntrustedId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Guid.NewGuid().ToString("N");
        }

        var trimmed = id.Trim();
        if (trimmed.Length > MaxIdLength)
        {
            return Guid.NewGuid().ToString("N");
        }

        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        return trimmed;
    }
}

/// <summary>
/// Curated one-click Studio presets.
/// </summary>
public static class BuiltInAudioPresets
{
    public static AudioPreset Nightcore { get; } = AudioPreset.Create(
        id: "builtin:nightcore",
        name: "Nightcore",
        tempo: 1.25,
        pitch: 1.25,
        isBuiltIn: true);

    public static AudioPreset Slowed { get; } = AudioPreset.Create(
        id: "builtin:slowed",
        name: "Slowed",
        tempo: 0.85,
        pitch: 0.85,
        isBuiltIn: true);

    public static AudioPreset SpedUp { get; } = AudioPreset.Create(
        id: "builtin:sped-up",
        name: "Sped up",
        tempo: 1.2,
        pitch: 1.2,
        isBuiltIn: true);

    public static AudioPreset BassBoosted { get; } = AudioPreset.Create(
        id: "builtin:bass-boosted",
        name: "Bass boosted",
        bassGainDb: 6.0,
        isBuiltIn: true);

    public static IReadOnlyList<AudioPreset> All { get; } =
    [
        Nightcore,
        Slowed,
        SpedUp,
        BassBoosted
    ];
}
