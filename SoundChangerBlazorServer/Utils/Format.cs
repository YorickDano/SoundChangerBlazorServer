using System.Globalization;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Consolidated UI formatting helpers for audio controls, durations, storage sizes,
/// account avatars, and YouTube metadata.
/// </summary>
public static class Format
{
    public static string Number(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string SliderPercent(double value, double min, double max)
    {
        if (max <= min)
        {
            return "0%";
        }

        var percent = Math.Clamp((value - min) / (max - min) * 100, 0, 100);
        return $"{percent.ToString("0.#", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>
    /// Formats a track duration uniformly as <c>M:SS</c> or <c>H:MM:SS</c>, returning
    /// <paramref name="empty"/> when null or non-positive.
    /// </summary>
    public static string Duration(TimeSpan? duration, string empty = "—")
    {
        if (duration is not { } value || value <= TimeSpan.Zero)
        {
            return empty;
        }

        var totalSeconds = (int)Math.Floor(value.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{seconds:00}");
    }

    public static string ClockWithTenths(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            return "00:00.0";
        }

        var totalTenths = (long)Math.Round(seconds * 10, MidpointRounding.AwayFromZero);
        var minutes = totalTenths / 600;
        var secs = (totalTenths % 600) / 10;
        var tenths = totalTenths % 10;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}.{tenths}");
    }

    public static double Megabytes(long bytes) => bytes / 1024d / 1024d;

    public static string Size(long bytes) =>
        Megabytes(bytes).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

    public static string WorkspaceStorage(long usedBytes, long quotaBytes) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Megabytes(usedBytes):F1} / {Megabytes(quotaBytes):F0} MB");

    public static string JobPercent(double? percent) =>
        percent is { } value && double.IsFinite(value)
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 100)}%")
            : string.Empty;

    public static string Eta(TimeSpan? eta)
    {
        if (eta is not { } value || value < TimeSpan.FromSeconds(1))
        {
            return string.Empty;
        }

        var totalSeconds = (int)Math.Ceiling(value.TotalSeconds);
        if (totalSeconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"~{totalSeconds}s");
        }

        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return seconds == 0
            ? string.Create(CultureInfo.InvariantCulture, $"~{minutes}m")
            : string.Create(CultureInfo.InvariantCulture, $"~{minutes}m {seconds}s");
    }

    public static string JobOperationLabel(AudioJobOperation operation) => operation switch
    {
        AudioJobOperation.YoutubeDownload => "YouTube download",
        AudioJobOperation.ApplyEffects => "Apply effects",
        AudioJobOperation.Cut => "Cut audio",
        AudioJobOperation.ConvertToMp3 => "Convert to MP3",
        _ => "Audio job"
    };

    public static string JobOperationShortLabel(AudioJobOperation operation) => operation switch
    {
        AudioJobOperation.YoutubeDownload => "YouTube",
        AudioJobOperation.ApplyEffects => "Effects",
        AudioJobOperation.Cut => "Cut",
        AudioJobOperation.ConvertToMp3 => "MP3",
        _ => "Job"
    };

    public static string JobElapsed(DateTimeOffset? startedUtc, DateTimeOffset? finishedUtc)
    {
        if (startedUtc is not { } start || finishedUtc is not { } finish || finish <= start)
        {
            return string.Empty;
        }

        var elapsed = finish - start;
        if (elapsed < TimeSpan.FromSeconds(1))
        {
            return "<1s";
        }

        var totalSeconds = (int)Math.Round(elapsed.TotalSeconds, MidpointRounding.AwayFromZero);
        if (totalSeconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds}s");
        }

        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return seconds == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{minutes}m")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}m {seconds}s");
    }

    public static string ProgressWidth(double percent) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(percent, 0, 100):0.#}%");

    public static string JobMetric(AudioJobSnapshot job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Status != AudioJobStatus.Running)
        {
            return string.Empty;
        }

        var pct = JobPercent(job.Percent);
        var eta = Eta(job.Eta);
        if (!string.IsNullOrEmpty(pct) && !string.IsNullOrEmpty(eta))
        {
            return $"{pct} · {eta}";
        }

        return !string.IsNullOrEmpty(pct) ? pct : eta;
    }

    public static string JobInlineBadge(AudioJobSnapshot job, string? runningPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Status == AudioJobStatus.Queued)
        {
            return "Queued";
        }

        var pct = JobPercent(job.Percent);
        if (!string.IsNullOrEmpty(pct))
        {
            return string.IsNullOrEmpty(runningPrefix) ? pct : $"{runningPrefix} · {pct}";
        }

        return !string.IsNullOrWhiteSpace(job.Stage)
            ? job.Stage
            : (string.IsNullOrEmpty(runningPrefix) ? "Loading…" : $"{runningPrefix}…");
    }

    public static string JobStageText(AudioJobSnapshot job, bool detailed = false)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Status == AudioJobStatus.Queued)
        {
            if (detailed)
            {
                return job.IsWaitingForGlobalSlot
                    ? "Queued · waiting for server slot"
                    : "Queued · waiting in workspace";
            }

            return job.IsWaitingForGlobalSlot ? "Waiting for server slot" : "Queued";
        }

        if (detailed && job.Operation == AudioJobOperation.YoutubeDownload)
        {
            return job.Stage switch
            {
                AudioJobStages.FetchingMetadata => "Fetching YouTube info…",
                AudioJobStages.Downloading => "Downloading from YouTube…",
                AudioJobStages.ConvertingToMp3 => "Converting YouTube audio to MP3…",
                AudioJobStages.Finalizing => "Saving to workspace…",
                _ => string.IsNullOrWhiteSpace(job.Stage) ? "Downloading from YouTube…" : job.Stage
            };
        }

        return string.IsNullOrWhiteSpace(job.Stage) ? "Processing…" : job.Stage;
    }

    public static string BassDecibels(double bassGainDb) =>
        FormatSignedTenths(bassGainDb, "dB");

    public static string PitchSemitones(double semitones) =>
        FormatSignedTenths(semitones, "st");

    private static string FormatSignedTenths(double value, string unit)
    {
        var rounded = Math.Round(value, 1);
        if (Math.Abs(rounded) < 0.05)
        {
            return $"0 {unit}";
        }

        var sign = rounded > 0 ? "+" : string.Empty;
        return $"{sign}{rounded.ToString("0.#", CultureInfo.InvariantCulture)} {unit}";
    }

    public static string PresetSummary(AudioPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        var parts = new List<string>(5);
        if (!AudioRanges.IsNeutralFactor(preset.Tempo))
        {
            parts.Add($"Tempo {Number(preset.Tempo)}x");
        }

        if (!AudioRanges.IsNeutralFactor(preset.Pitch))
        {
            parts.Add($"Pitch {Number(preset.Pitch)}x");
        }

        if (!AudioRanges.IsNeutralBass(preset.BassGainDb))
        {
            parts.Add($"Bass {BassDecibels(preset.BassGainDb)}");
        }

        if (!AudioRanges.IsNeutralFactor(preset.Volume))
        {
            parts.Add($"Vol {Number(preset.Volume)}x");
        }

        if (!AudioRanges.IsNeutralQuality(preset.Quality))
        {
            parts.Add($"Quality {Number(preset.Quality)}x");
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "Flat (default)";
    }

    public static string Views(long? views)
    {
        if (views is not { } value || value <= 0)
        {
            return string.Empty;
        }

        return value switch
        {
            >= 999_500_000 => $"{Compact(value / 1_000_000_000d)}B views",
            >= 999_500 => $"{Compact(value / 1_000_000d)}M views",
            >= 1_000 => $"{Compact(value / 1_000d)}K views",
            _ => $"{value.ToString("N0", CultureInfo.InvariantCulture)} views"
        };
    }

    public static string PublishedYear(DateTime? publishedAtUtc) =>
        publishedAtUtc is { } value
            ? value.Year.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

    public static string UserInitials(string? displayName, string? email)
    {
        var source = displayName ?? email;
        if (string.IsNullOrWhiteSpace(source))
        {
            return "?";
        }

        var parts = source.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        }

        return char.ToUpperInvariant(source.Trim()[0]).ToString();
    }

    private static string Compact(double value) =>
        value >= 10
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
}
