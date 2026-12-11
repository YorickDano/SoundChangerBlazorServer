namespace SoundChanger.Core.Options;

/// <summary>
/// Resource limits that keep one guest or user from exhausting disk, CPU, or
/// external quotas for everyone else. Bound from the <c>AudioLimits</c>
/// configuration section; defaults are safe for a small shared instance.
/// </summary>
public sealed class AudioLimitsOptions
{
    public const string SectionName = "AudioLimits";

    /// <summary>Disk quota for an anonymous guest workspace, in megabytes.</summary>
    public double GuestQuotaMegabytes { get; set; } = 500;

    /// <summary>Disk quota for a signed-in user workspace, in megabytes.</summary>
    public double UserQuotaMegabytes { get; set; } = 2048;

    /// <summary>Largest single upload accepted, in megabytes.</summary>
    public double MaxUploadMegabytes { get; set; } = 256;

    /// <summary>Longest source track (upload or YouTube) accepted, in minutes.</summary>
    public double MaxTrackDurationMinutes { get; set; } = 30;

    /// <summary>Longest rendered output (after tempo changes) accepted, in minutes.</summary>
    public double MaxOutputDurationMinutes { get; set; } = 60;

    /// <summary>
    /// Concurrent CPU-heavy jobs (effects, cuts, conversions) across all users.
    /// Zero or less means half of the logical processors (at least one).
    /// </summary>
    public int MaxConcurrentProcessingJobs { get; set; }

    /// <summary>Concurrent YouTube downloads across all users.</summary>
    public int MaxConcurrentDownloads { get; set; } = 3;

    /// <summary>Jobs allowed to wait per lane before new ones are rejected as "server busy".</summary>
    public int MaxQueuedJobs { get; set; } = 50;

    /// <summary>Most playlist entries returned to the UI.</summary>
    public int MaxPlaylistItems { get; set; } = 200;

    private const double MaxSafeMegabytes = 1_000_000_000; // ~1 PB, well below long.MaxValue bytes.
    private const double MaxSafeDurationMinutes = 525_600; // 1 year, well below TimeSpan.MaxValue.

    public long GuestQuotaBytes => MegabytesToBytes(GuestQuotaMegabytes);

    public long UserQuotaBytes => MegabytesToBytes(UserQuotaMegabytes);

    public long MaxUploadBytes => MegabytesToBytes(MaxUploadMegabytes);

    public TimeSpan MaxTrackDuration => TimeSpan.FromMinutes(Math.Clamp(MaxTrackDurationMinutes, 0.01, MaxSafeDurationMinutes));

    public TimeSpan MaxOutputDuration => TimeSpan.FromMinutes(Math.Clamp(MaxOutputDurationMinutes, 0.01, MaxSafeDurationMinutes));

    public int EffectiveMaxConcurrentProcessingJobs =>
        MaxConcurrentProcessingJobs > 0
            ? MaxConcurrentProcessingJobs
            : Math.Max(1, Environment.ProcessorCount / 2);

    public int EffectiveMaxConcurrentDownloads => Math.Max(1, MaxConcurrentDownloads);

    public int EffectiveMaxQueuedJobs => Math.Max(0, MaxQueuedJobs);

    public int EffectiveMaxPlaylistItems => Math.Max(1, MaxPlaylistItems);

    public long GetQuotaBytes(bool isGuest) => isGuest ? GuestQuotaBytes : UserQuotaBytes;

    /// <summary>
    /// Validates configuration values at startup so typos or negative limits fail fast
    /// instead of being silently clamped.
    /// </summary>
    public void Validate()
    {
        ValidateRange(GuestQuotaMegabytes, nameof(GuestQuotaMegabytes), MaxSafeMegabytes);
        ValidateRange(UserQuotaMegabytes, nameof(UserQuotaMegabytes), MaxSafeMegabytes);
        ValidateRange(MaxUploadMegabytes, nameof(MaxUploadMegabytes), MaxSafeMegabytes);
        ValidateRange(MaxTrackDurationMinutes, nameof(MaxTrackDurationMinutes), MaxSafeDurationMinutes);
        ValidateRange(MaxOutputDurationMinutes, nameof(MaxOutputDurationMinutes), MaxSafeDurationMinutes);

        if (MaxConcurrentProcessingJobs < 0)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxConcurrentProcessingJobs)} must be 0 (auto) or positive.");
        }

        if (MaxConcurrentDownloads < 1)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxConcurrentDownloads)} must be at least 1.");
        }

        if (MaxQueuedJobs < 0)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxQueuedJobs)} must be 0 or greater.");
        }

        if (MaxPlaylistItems < 1)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxPlaylistItems)} must be at least 1.");
        }
    }

    private static void ValidateRange(double value, string name, double max)
    {
        if (!double.IsFinite(value) || value <= 0 || value > max)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{name} must be a finite number greater than 0 and at most {max}.");
        }
    }

    private static long MegabytesToBytes(double megabytes)
    {
        if (!double.IsFinite(megabytes) || megabytes <= 0)
        {
            return 0;
        }

        var clamped = Math.Min(megabytes, MaxSafeMegabytes);
        return (long)(clamped * 1024 * 1024);
    }
}
