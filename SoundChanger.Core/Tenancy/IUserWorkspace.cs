using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspace
{
    string RootPath { get; }

    IAudioService AudioService { get; }

    AudioLimitsOptions Limits { get; }

    /// <summary>Disk quota for this workspace in bytes.</summary>
    long QuotaBytes { get; }

    /// <summary>
    /// Cached bytes stored on disk under <see cref="RootPath"/>, suitable for
    /// frequent UI renders without walking the filesystem on every render.
    /// </summary>
    long CachedUsedBytes { get; }

    /// <summary>State of this workspace's current audio job, for UI status.</summary>
    AudioJobState JobState { get; }

    /// <summary>
    /// Number of queued jobs waiting in the queue this workspace is currently blocked on,
    /// or 0 when not queued.
    /// </summary>
    int QueuedJobCount { get; }

    /// <summary>True while any background job is queued or running in this workspace.</summary>
    bool HasActiveJobs { get; }

    /// <summary>True while any file or staging directory path is reserved in this workspace.</summary>
    bool HasReservedPaths { get; }

    /// <summary>Latest guest-to-user adoption notice for UI display, or null when none is active.</summary>
    GuestAdoptionResult? AdoptionNotice { get; }

    /// <summary>Raised (on any thread) when <see cref="JobState"/> changes.</summary>
    event Action? JobStateChanged;

    /// <summary>Raised (on any thread) when the workspace's background job list or progress changes.</summary>
    event Action? JobsChanged;

    /// <summary>Raised (on any thread) when files in this workspace change on disk.</summary>
    event Action? StorageChanged;

    /// <summary>
    /// Raised (on any thread) when a guest workspace is adopted into a signed-in user
    /// workspace so other open tabs can reload cleanly under the new identity.
    /// </summary>
    event Action? Moved;

    /// <summary>Raised after an expired or evicted workspace is detached from the manager.</summary>
    event Action<WorkspaceCloseReason>? Closed;

    void MarkActive();

    void OnTabOpened();

    void OnTabClosed();

    /// <summary>Entry gate for new user operations; in-flight work is not affected.</summary>
    void EnsureAcceptingNewWork();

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

    (string BaseName, WriteReservation Reservation) ReserveUniqueFileName(
        string baseName,
        params string[] extensions);

    /// <summary>
    /// Atomically reserves <paramref name="bytes"/> (enforcing local, global, and host disk quotas)
    /// and protects <paramref name="paths"/> from deletion or collision until disposed.
    /// </summary>
    WriteReservation ReserveWrite(long bytes, params string[] paths);

    bool IsPathReserved(string fullPath);

    /// <summary>
    /// Throws <see cref="Services.UserFacingException"/> when writing
    /// <paramref name="requiredBytes"/> more would exceed the quota.
    /// </summary>
    void EnsureSpaceAvailable(long requiredBytes);

    /// <summary>
    /// Verifies the workspace is still within its disk quota after writing a file.
    /// Throws <see cref="Services.UserFacingException"/> if exceeded.
    /// </summary>
    void VerifyWithinQuota();

    /// <summary>Invalidates cached disk usage and notifies UI listeners.</summary>
    void NotifyStorageChanged();

    /// <summary>
    /// Runs expensive audio work through the shared job scheduler (bounded
    /// global concurrency, one job per lane per workspace) and tracks <see cref="JobState"/>.
    /// </summary>
    Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Unified write pipeline: reserves a unique output path, fails fast on quota,
    /// reserves bytes inside the scheduler slot, verifies quota after writing, deletes partial
    /// outputs on failure, and registers the completed track in the workspace library using
    /// <see cref="CancellationToken.None"/>. Callers must reserve any source input paths before
    /// probing and across this call.
    /// </summary>
    Task<AudioFile> RenderNewFileAsync(
        AudioFile target,
        long estimatedBytes,
        AudioJobKind kind,
        Func<string, CancellationToken, Task<AudioMediaInfo?>> render,
        CancellationToken cancellationToken = default);
}
