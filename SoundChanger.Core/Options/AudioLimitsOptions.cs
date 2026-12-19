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

    /// <summary>Maximum number of concurrent live guest workspaces across the instance.</summary>
    public int MaxLiveGuestWorkspaces { get; set; } = 200;

    /// <summary>Maximum number of live guest workspaces owned by a single client IP.</summary>
    public int MaxGuestWorkspacesPerIp { get; set; } = 5;

    /// <summary>Maximum number of concurrent Blazor circuits open for guests from a single client IP.</summary>
    public int MaxGuestCircuitsPerIp { get; set; } = 5;

    /// <summary>
    /// Absolute maximum lifetime of a guest workspace regardless of open tabs, in minutes.
    /// </summary>
    public int GuestMaxLifetimeMinutes { get; set; } = 360;

    /// <summary>
    /// Maximum share of <see cref="MaxGlobalStorageMegabytes"/> that guest workspaces combined
    /// may occupy (1–100%). Remaining capacity is reserved for signed-in users.
    /// </summary>
    public int MaxGuestStoragePercent { get; set; } = 50;

    private const double MaxSafeMegabytes = 1_000_000_000; // ~1 PB, well below long.MaxValue bytes.
    private const double MaxSafeDurationMinutes = 525_600; // 1 year, well below TimeSpan.MaxValue.
    private const int MaxSafeTimeoutSeconds = 86_400; // 24 hours.
    private const int MaxSafeMaintenanceMinutes = 43_200; // 30 days.
    private const int MaxSafeConcurrency = 10_000;
    private const int MaxSafeQueuedJobs = 100_000;
    private const int MaxSafePlaylistItems = 10_000;
    private const int MaxSafeGuestWorkspaces = 100_000;
    private const int MaxSafePerIpGuests = 10_000;

    public long GuestQuotaBytes => MegabytesToBytes(GuestQuotaMegabytes);

    public long UserQuotaBytes => MegabytesToBytes(UserQuotaMegabytes);

    public long MaxUploadBytes => MegabytesToBytes(MaxUploadMegabytes);

    public long MaxDownloadBytes => MegabytesToBytes(MaxDownloadMegabytes);

    public long MaxGlobalStorageBytes => MegabytesToBytes(MaxGlobalStorageMegabytes);

    public long MaxGuestStorageBytes =>
        (long)(MaxGlobalStorageBytes * (Math.Clamp(MaxGuestStoragePercent, 1, 100) / 100.0));

    public TimeSpan GuestMaxLifetime =>
        TimeSpan.FromMinutes(Math.Clamp(GuestMaxLifetimeMinutes, 1, MaxSafeMaintenanceMinutes));

    public TimeSpan MaxTrackDuration => TimeSpan.FromMinutes(Math.Clamp(MaxTrackDurationMinutes, 0.01, MaxSafeDurationMinutes));

    public TimeSpan MaxOutputDuration => TimeSpan.FromMinutes(Math.Clamp(MaxOutputDurationMinutes, 0.01, MaxSafeDurationMinutes));

    public TimeSpan DownloadTimeout => TimeSpan.FromSeconds(Math.Clamp(DownloadTimeoutSeconds, 1, MaxSafeTimeoutSeconds));

    public TimeSpan ProcessingTimeout => TimeSpan.FromSeconds(Math.Clamp(ProcessingTimeoutSeconds, 1, MaxSafeTimeoutSeconds));

    public TimeSpan UnreferencedFileTtl => TimeSpan.FromMinutes(Math.Clamp(UnreferencedFileTtlMinutes, 1, MaxSafeMaintenanceMinutes));

    /// <summary>
    /// Age threshold for deleting orphaned <c>soundchanger-*.wav</c> temp files:
    /// <c>ProcessingTimeout * 2</c>, so an active processing job's temp WAV can never be deleted mid-run.
    /// </summary>
    public TimeSpan TempFileMaxAge => TimeSpan.FromTicks(ProcessingTimeout.Ticks * 2);

    public TimeSpan StorageCleanupInterval => TimeSpan.FromMinutes(Math.Clamp(StorageCleanupIntervalMinutes, 1, MaxSafeMaintenanceMinutes));

    public int EffectiveMaxConcurrentProcessingJobs =>
        MaxConcurrentProcessingJobs > 0
            ? MaxConcurrentProcessingJobs
            : Math.Max(1, Environment.ProcessorCount / 2);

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

        ValidateIntRange(MaxConcurrentProcessingJobs, nameof(MaxConcurrentProcessingJobs), 0, MaxSafeConcurrency);
        ValidateIntRange(MaxConcurrentDownloads, nameof(MaxConcurrentDownloads), 1, MaxSafeConcurrency);
        ValidateIntRange(MaxQueuedJobs, nameof(MaxQueuedJobs), 0, MaxSafeQueuedJobs);
        ValidateIntRange(MaxPlaylistItems, nameof(MaxPlaylistItems), 1, MaxSafePlaylistItems);
        ValidateIntRange(DownloadTimeoutSeconds, nameof(DownloadTimeoutSeconds), 1, MaxSafeTimeoutSeconds);
        ValidateIntRange(ProcessingTimeoutSeconds, nameof(ProcessingTimeoutSeconds), 1, MaxSafeTimeoutSeconds);
        ValidateIntRange(UnreferencedFileTtlMinutes, nameof(UnreferencedFileTtlMinutes), 1, MaxSafeMaintenanceMinutes);
        ValidateIntRange(StorageCleanupIntervalMinutes, nameof(StorageCleanupIntervalMinutes), 1, MaxSafeMaintenanceMinutes);
        ValidateIntRange(MaxLiveGuestWorkspaces, nameof(MaxLiveGuestWorkspaces), 1, MaxSafeGuestWorkspaces);
        ValidateIntRange(MaxGuestWorkspacesPerIp, nameof(MaxGuestWorkspacesPerIp), 1, MaxSafePerIpGuests);
        ValidateIntRange(MaxGuestCircuitsPerIp, nameof(MaxGuestCircuitsPerIp), 1, MaxSafePerIpGuests);
        ValidateIntRange(GuestMaxLifetimeMinutes, nameof(GuestMaxLifetimeMinutes), 1, MaxSafeMaintenanceMinutes);
        ValidateIntRange(MaxGuestStoragePercent, nameof(MaxGuestStoragePercent), 1, 100);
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
