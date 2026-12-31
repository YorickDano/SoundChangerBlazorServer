using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspace
{
    string RootPath { get; }

    AudioService AudioService { get; }

    AudioLimitsOptions Limits { get; }

    /// <summary>Disk quota for this workspace in bytes.</summary>
    long QuotaBytes { get; }

    /// <summary>Storage used by registered tracks, excluding pending writes.</summary>
    long UsedBytes { get; }

    /// <summary>State of this workspace's current audio job, for UI status.</summary>
    AudioJobState JobState { get; }

    /// <summary>True while an uploaded file needs the busy processing lane for transcoding.</summary>
    bool HasWaitingUpload { get; }

    /// <summary>
    /// Number of queued jobs waiting in the queue this workspace is currently blocked on,
    /// or 0 when not queued.
    /// </summary>
    int QueuedJobCount { get; }

    /// <summary>True while queued jobs, running jobs or pending files require sign-in confirmation.</summary>
    bool HasWorkInFlight { get; }

    /// <summary>Latest guest-to-user adoption notice for UI display, or null when none is active.</summary>
    GuestAdoptionResult? AdoptionNotice { get; }

    /// <summary>
    /// Raised (on any thread) when workspace state changes (job state, background jobs,
    /// storage usage, library tracks, or adoption notice).
    /// </summary>
    event Action? Changed;

    /// <summary>
    /// Raised (on any thread) when a guest workspace is adopted into a signed-in user
    /// workspace so other open tabs can reload cleanly under the new identity.
    /// </summary>
    event Action? Moved;

    /// <summary>Raised after an expired or evicted workspace is detached from the manager.</summary>
    event Action<WorkspaceCloseReason>? Closed;

    void MarkActive();

    /// <summary>Counts one tab until the returned handle is disposed.</summary>
    IDisposable OpenTab();

    /// <summary>Returns a snapshot of active and recent background jobs for this workspace.</summary>
    IReadOnlyList<AudioJobSnapshot> GetJobs();

    /// <summary>Cancels a queued or running background job in this workspace.</summary>
    bool CancelJob(Guid jobId);

    /// <summary>Removes a completed, failed, or cancelled job entry from this workspace's job list.</summary>
    bool DismissJob(Guid jobId);

    /// <summary>Clears all completed, failed, and cancelled job entries in this workspace.</summary>
    int ClearFinishedJobs();

    /// <summary>Clears the current <see cref="AdoptionNotice"/> and notifies storage listeners.</summary>
    void DismissAdoptionNotice();
}
