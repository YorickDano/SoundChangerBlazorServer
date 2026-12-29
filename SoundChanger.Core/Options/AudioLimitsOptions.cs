using System.ComponentModel.DataAnnotations;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Options;

/// <summary>
/// Resource limits that keep one guest or user from exhausting disk, CPU, or
/// external quotas for everyone else. Bound from the <c>AudioLimits</c>
/// configuration section; defaults are safe for a small shared instance.
/// </summary>
public sealed class AudioLimitsOptions
{
    public const string SectionName = "AudioLimits";

    private const double MaxSafeMegabytes = 1_000_000_000; // ~1 PB, well below long.MaxValue bytes.
    private const double MaxSafeDurationMinutes = 525_600; // 1 year, well below TimeSpan.MaxValue.
    private const int MaxSafeTimeoutSeconds = 86_400; // 24 hours.
    private const int MaxSafeMaintenanceMinutes = 43_200; // 30 days.
    private const int MaxSafeConcurrency = 10_000;
    private const int MaxSafeQueuedJobs = 100_000;
    private const int MaxSafePendingJobsPerWorkspaceLane = 50;
    private const int MaxSafeJobHistoryPerWorkspace = 100;
    private const int MaxSafePlaylistItems = 10_000;
    private const int MaxSafeGuestWorkspaces = 100_000;
    private const int MaxSafePerIpGuests = 10_000;

    /// <summary>Disk quota for an anonymous guest workspace, in megabytes.</summary>
    [Range(0.0001, MaxSafeMegabytes)]
    public double GuestQuotaMegabytes { get; set; } = 500;

    /// <summary>Disk quota for a signed-in user workspace, in megabytes.</summary>
    [Range(0.0001, MaxSafeMegabytes)]
    public double UserQuotaMegabytes { get; set; } = 2048;

    /// <summary>Largest single upload accepted, in megabytes.</summary>
    [Range(0.0001, MaxSafeMegabytes)]
    public double MaxUploadMegabytes { get; set; } = 256;

    /// <summary>Longest source track (upload or YouTube) accepted, in minutes.</summary>
    [Range(0.01, MaxSafeDurationMinutes)]
    public double MaxTrackDurationMinutes { get; set; } = 30;

    /// <summary>Longest rendered output (after tempo changes) accepted, in minutes.</summary>
    [Range(0.01, MaxSafeDurationMinutes)]
    public double MaxOutputDurationMinutes { get; set; } = 60;

    /// <summary>
    /// Concurrent CPU-heavy jobs (effects, cuts, conversions) across all users.
    /// Zero or less means half of the logical processors (at least one).
    /// </summary>
    [Range(0, MaxSafeConcurrency)]
    public int MaxConcurrentProcessingJobs { get; set; }

    /// <summary>Concurrent YouTube downloads across all users.</summary>
    [Range(1, MaxSafeConcurrency)]
    public int MaxConcurrentDownloads { get; set; } = 3;

    /// <summary>Jobs allowed to wait per lane before new ones are rejected as "server busy".</summary>
    [Range(0, MaxSafeQueuedJobs)]
    public int MaxQueuedJobs { get; set; } = 50;

    /// <summary>Maximum active plus locally queued background jobs per workspace per lane.</summary>
    [Range(1, MaxSafePendingJobsPerWorkspaceLane)]
    public int MaxPendingJobsPerWorkspaceLane { get; set; } = 5;

    /// <summary>Maximum completed, failed, or cancelled job entries kept in memory per workspace.</summary>
    [Range(1, MaxSafeJobHistoryPerWorkspace)]
    public int MaxJobHistoryPerWorkspace { get; set; } = 20;

    /// <summary>
    /// Concurrent waveform peak extractions across all users.
    /// Zero means one quarter of the logical processors (at least one).
    /// </summary>
    [Range(0, MaxSafeConcurrency)]
    public int MaxConcurrentPeakJobs { get; set; }

    /// <summary>Peak extraction jobs allowed to wait in the Peaks lane before new ones are rejected as "server busy".</summary>
    [Range(0, MaxSafeQueuedJobs)]
    public int MaxQueuedPeakJobs { get; set; } = 16;

    /// <summary>
    /// Most playlist entries returned to the UI.
    /// Each 50 entries costs 1 YouTube Data API quota unit on an uncached browse (up to 200 units at 10,000).
    /// </summary>
    [Range(1, MaxSafePlaylistItems)]
    public int MaxPlaylistItems { get; set; } = 200;

    /// <summary>Maximum single YouTube audio download size passed to yt-dlp (--max-filesize), in megabytes.</summary>
    [Range(0.0001, MaxSafeMegabytes)]
    public double MaxDownloadMegabytes { get; set; } = 200;

    /// <summary>Maximum time a single YouTube download or playlist fetch may run, in seconds.</summary>
    [Range(1, MaxSafeTimeoutSeconds)]
    public int DownloadTimeoutSeconds { get; set; } = 300;

    /// <summary>Maximum time a single audio processing, cutting, or conversion job may run, in seconds.</summary>
    [Range(1, MaxSafeTimeoutSeconds)]
    public int ProcessingTimeoutSeconds { get; set; } = 600;

    /// <summary>Maximum combined disk usage across all workspaces, in megabytes.</summary>
    [Range(0.0001, MaxSafeMegabytes)]
    public double MaxGlobalStorageMegabytes { get; set; } = 10_240;

    /// <summary>Free space to preserve on the audio volume for SQLite, keys and logs, in MiB. Zero disables the margin.</summary>
    [Range(0, MaxSafeMegabytes)]
    public double MinFreeDiskMegabytes { get; set; } = 512;

    /// <summary>How long an unreferenced file inside an active workspace may stay before cleanup, in minutes.</summary>
    [Range(1, MaxSafeMaintenanceMinutes)]
    public int UnreferencedFileTtlMinutes { get; set; } = 360;

    /// <summary>Interval between periodic storage cleanup passes, in minutes.</summary>
    [Range(1, MaxSafeMaintenanceMinutes)]
    public int StorageCleanupIntervalMinutes { get; set; } = 15;

    /// <summary>Maximum number of concurrent live guest workspaces across the instance.</summary>
    [Range(1, MaxSafeGuestWorkspaces)]
    public int MaxLiveGuestWorkspaces { get; set; } = 200;

    /// <summary>Maximum number of live guest workspaces owned by a single client IP.</summary>
    [Range(1, MaxSafePerIpGuests)]
    public int MaxGuestWorkspacesPerIp { get; set; } = 10;

    /// <summary>Guest workspaces across all /56 prefixes of one IPv6 /48.</summary>
    [Range(1, MaxSafeGuestWorkspaces)]
    public int MaxGuestWorkspacesPerNetwork { get; set; } = 20;

    /// <summary>Guest jobs queued or running in each lane per client IP.</summary>
    [Range(1, MaxSafePerIpGuests)]
    public int MaxLaneJobsPerGuestIp { get; set; } = 3;

    /// <summary>Concurrent Blazor circuits per guest workspace or signed-in account.</summary>
    [Range(1, MaxSafePerIpGuests)]
    public int MaxCircuitsPerWorkspace { get; set; } = 8;

    /// <summary>Inactivity before guest tabs become eligible for eviction under pressure.</summary>
    [Range(1, MaxSafeMaintenanceMinutes)]
    public int GuestTabIdleMinutes { get; set; } = 30;

    public TimeSpan GuestTabIdle => TimeSpan.FromMinutes(GuestTabIdleMinutes);

    /// <summary>Maximum number of concurrent Blazor circuits open for guests from a single client IP.</summary>
    [Range(1, MaxSafePerIpGuests)]
    public int MaxGuestCircuitsPerIp { get; set; } = 15;

    /// <summary>
    /// Absolute maximum lifetime of a guest workspace regardless of open tabs, in minutes.
    /// </summary>
    [Range(1, MaxSafeMaintenanceMinutes)]
    public int GuestMaxLifetimeMinutes { get; set; } = 360;

    /// <summary>
    /// Maximum share of <see cref="MaxGlobalStorageMegabytes"/> that guest workspaces combined
    /// may occupy (1–100%). Remaining capacity is reserved for signed-in users.
    /// </summary>
    [Range(1, 100)]
    public int MaxGuestStoragePercent { get; set; } = 50;

    /// <summary>Maximum aggregate percentage of temporary storage for signed-in accounts.</summary>
    [Range(1, 100)]
    public int MaxUserStoragePercent { get; set; } = 80;

    public long MaxUserStorageBytes =>
        (long)(MaxGlobalStorageBytes * (MaxUserStoragePercent / 100.0));

    public long GuestQuotaBytes => ByteSize.FromMegabytes(GuestQuotaMegabytes, MaxSafeMegabytes);

    public long UserQuotaBytes => ByteSize.FromMegabytes(UserQuotaMegabytes, MaxSafeMegabytes);

    public long MaxUploadBytes => ByteSize.FromMegabytes(MaxUploadMegabytes, MaxSafeMegabytes);

    public long MaxDownloadBytes => ByteSize.FromMegabytes(MaxDownloadMegabytes, MaxSafeMegabytes);

    public long MinFreeDiskBytes => ByteSize.FromMegabytes(MinFreeDiskMegabytes, MaxSafeMegabytes);

    public long MaxGlobalStorageBytes => ByteSize.FromMegabytes(MaxGlobalStorageMegabytes, MaxSafeMegabytes);

    public long MaxGuestStorageBytes =>
        (long)(MaxGlobalStorageBytes * (MaxGuestStoragePercent / 100.0));

    public TimeSpan GuestMaxLifetime => TimeSpan.FromMinutes(GuestMaxLifetimeMinutes);

    public TimeSpan MaxTrackDuration => TimeSpan.FromMinutes(MaxTrackDurationMinutes);

    public TimeSpan MaxOutputDuration => TimeSpan.FromMinutes(MaxOutputDurationMinutes);

    public TimeSpan DownloadTimeout => TimeSpan.FromSeconds(DownloadTimeoutSeconds);

    public TimeSpan ProcessingTimeout => TimeSpan.FromSeconds(ProcessingTimeoutSeconds);

    public TimeSpan UnreferencedFileTtl => TimeSpan.FromMinutes(UnreferencedFileTtlMinutes);

    public TimeSpan StorageCleanupInterval => TimeSpan.FromMinutes(StorageCleanupIntervalMinutes);

    public int EffectiveMaxConcurrentProcessingJobs =>
        MaxConcurrentProcessingJobs > 0
            ? MaxConcurrentProcessingJobs
            : Math.Max(1, Environment.ProcessorCount / 2);

    public int EffectiveMaxConcurrentPeakJobs =>
        MaxConcurrentPeakJobs > 0
            ? MaxConcurrentPeakJobs
            : Math.Max(1, Environment.ProcessorCount / 4);

    public long GetQuotaBytes(bool isGuest) => isGuest ? GuestQuotaBytes : UserQuotaBytes;
}
