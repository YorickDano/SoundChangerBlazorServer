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

    public long GuestQuotaBytes => MegabytesToBytes(GuestQuotaMegabytes);

    public long UserQuotaBytes => MegabytesToBytes(UserQuotaMegabytes);

    public long MaxUploadBytes => MegabytesToBytes(MaxUploadMegabytes);

    public TimeSpan MaxTrackDuration => TimeSpan.FromMinutes(Math.Max(0.01, MaxTrackDurationMinutes));

    public TimeSpan MaxOutputDuration => TimeSpan.FromMinutes(Math.Max(0.01, MaxOutputDurationMinutes));

    public int EffectiveMaxConcurrentProcessingJobs =>
        MaxConcurrentProcessingJobs > 0
            ? MaxConcurrentProcessingJobs
            : Math.Max(1, Environment.ProcessorCount / 2);

    public int EffectiveMaxConcurrentDownloads => Math.Max(1, MaxConcurrentDownloads);

    public int EffectiveMaxQueuedJobs => Math.Max(0, MaxQueuedJobs);

    public int EffectiveMaxPlaylistItems => Math.Max(1, MaxPlaylistItems);

    public long GetQuotaBytes(bool isGuest) => isGuest ? GuestQuotaBytes : UserQuotaBytes;

    private static long MegabytesToBytes(double megabytes) =>
        (long)(Math.Max(0, megabytes) * 1024 * 1024);
}
