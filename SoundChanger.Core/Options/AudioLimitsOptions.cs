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

    /// <summary>Maximum single YouTube audio download size passed to yt-dlp (--max-filesize), in megabytes.</summary>
    public double MaxDownloadMegabytes { get; set; } = 200;

    /// <summary>Maximum time a single YouTube download or playlist fetch may run, in seconds.</summary>
    public int DownloadTimeoutSeconds { get; set; } = 300;

    /// <summary>Maximum time a single audio processing, cutting, or conversion job may run, in seconds.</summary>
    public int ProcessingTimeoutSeconds { get; set; } = 600;

    /// <summary>Maximum combined disk usage across all workspaces, in megabytes.</summary>
    public double MaxGlobalStorageMegabytes { get; set; } = 10_240;

    /// <summary>How long an unreferenced file inside an active workspace may stay before cleanup, in minutes.</summary>
    public int UnreferencedFileTtlMinutes { get; set; } = 360;

    /// <summary>Interval between periodic storage cleanup passes, in minutes.</summary>
    public int StorageCleanupIntervalMinutes { get; set; } = 15;

    private const double MaxSafeMegabytes = 1_000_000_000; // ~1 PB, well below long.MaxValue bytes.
    private const double MaxSafeDurationMinutes = 525_600; // 1 year, well below TimeSpan.MaxValue.
    private const int MaxSafeTimeoutSeconds = 86_400; // 24 hours.
    private const int MaxSafeCleanupIntervalMinutes = 43_200; // 30 days.

    public long GuestQuotaBytes => MegabytesToBytes(GuestQuotaMegabytes);

    public long UserQuotaBytes => MegabytesToBytes(UserQuotaMegabytes);

    public long MaxUploadBytes => MegabytesToBytes(MaxUploadMegabytes);

    public long MaxDownloadBytes => MegabytesToBytes(MaxDownloadMegabytes);

    public long MaxGlobalStorageBytes => MegabytesToBytes(MaxGlobalStorageMegabytes);

    public TimeSpan MaxTrackDuration => TimeSpan.FromMinutes(Math.Clamp(MaxTrackDurationMinutes, 0.01, MaxSafeDurationMinutes));

    public TimeSpan MaxOutputDuration => TimeSpan.FromMinutes(Math.Clamp(MaxOutputDurationMinutes, 0.01, MaxSafeDurationMinutes));

    public TimeSpan DownloadTimeout => TimeSpan.FromSeconds(Math.Clamp(DownloadTimeoutSeconds, 1, MaxSafeTimeoutSeconds));

    public TimeSpan ProcessingTimeout => TimeSpan.FromSeconds(Math.Clamp(ProcessingTimeoutSeconds, 1, MaxSafeTimeoutSeconds));

    public TimeSpan UnreferencedFileTtl => TimeSpan.FromMinutes(Math.Clamp(UnreferencedFileTtlMinutes, 1, MaxSafeCleanupIntervalMinutes));

    /// <summary>
    /// Age threshold for deleting orphaned <c>soundchanger-*.wav</c> temp files:
    /// <c>ProcessingTimeout * 2</c>, so an active processing job's temp WAV can never be deleted mid-run.
    /// </summary>
    public TimeSpan TempFileMaxAge => TimeSpan.FromTicks(ProcessingTimeout.Ticks * 2);

    public TimeSpan StorageCleanupInterval => TimeSpan.FromMinutes(Math.Clamp(StorageCleanupIntervalMinutes, 1, MaxSafeCleanupIntervalMinutes));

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
        ValidateRange(MaxDownloadMegabytes, nameof(MaxDownloadMegabytes), MaxSafeMegabytes);
        ValidateRange(MaxGlobalStorageMegabytes, nameof(MaxGlobalStorageMegabytes), MaxSafeMegabytes);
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

        ValidateIntRange(DownloadTimeoutSeconds, nameof(DownloadTimeoutSeconds), 1, MaxSafeTimeoutSeconds);
        ValidateIntRange(ProcessingTimeoutSeconds, nameof(ProcessingTimeoutSeconds), 1, MaxSafeTimeoutSeconds);
        ValidateIntRange(UnreferencedFileTtlMinutes, nameof(UnreferencedFileTtlMinutes), 1, MaxSafeCleanupIntervalMinutes);
        ValidateIntRange(StorageCleanupIntervalMinutes, nameof(StorageCleanupIntervalMinutes), 1, MaxSafeCleanupIntervalMinutes);
    }

    private static void ValidateRange(double value, string name, double max)
    {
        if (!double.IsFinite(value) || value <= 0 || value > max)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{name} must be a finite number greater than 0 and at most {max}.");
        }
    }

    private static void ValidateIntRange(int value, string name, int min, int max)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{name} must be between {min} and {max}.");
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
