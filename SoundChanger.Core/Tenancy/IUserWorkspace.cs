using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspace : IDisposable
{
    string WorkspaceKey { get; }

    string RootPath { get; }

    IAudioService AudioService { get; }

    bool IsGuest { get; }

    DateTimeOffset LastAccessedUtc { get; }

    int ActiveTabs { get; }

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

    /// <summary>Raised (on any thread) when <see cref="JobState"/> changes.</summary>
    event Action? JobStateChanged;

    /// <summary>Raised (on any thread) when files in this workspace change on disk.</summary>
    event Action? StorageChanged;

    void MarkActive();

    void OnTabOpened();

    void OnTabClosed();

    string ReserveUniqueFileName(
        string baseName,
        Func<string, bool>? isPathInUse,
        params string[] extensions);

    void ReservePaths(params string[] paths);

    void ReleaseReservedPaths(params string[] paths);

    /// <summary>Returns normalized full file paths currently reserved by in-flight writes.</summary>
    IReadOnlyCollection<string> GetReservedPaths();

    /// <summary>Authoritative bytes currently stored on disk under <see cref="RootPath"/>.</summary>
    long GetUsedBytes();

    /// <summary>
    /// Deletes unused, unreserved files older than <paramref name="minAge"/>
    /// inside this workspace (oldest first). When <paramref name="bytesToFree"/> is set,
    /// stops as soon as at least that many bytes have been reclaimed.
    /// </summary>
    FileCleanupResult DeleteUnusedFiles(TimeSpan minAge, long? bytesToFree = null);

    /// <summary>
    /// Throws <see cref="Services.AudioLimitExceededException"/> when writing
    /// <paramref name="requiredBytes"/> more would exceed the quota, and returns
    /// remaining available bytes before the write.
    /// </summary>
    long EnsureSpaceAvailable(long requiredBytes);

    /// <summary>
    /// Verifies the workspace is still within its disk quota after writing a file.
    /// Throws <see cref="Services.AudioLimitExceededException"/> if exceeded.
    /// </summary>
    void VerifyWithinQuota();

    /// <summary>
    /// Atomically checks quota and reserves <paramref name="bytes"/> for an
    /// in-flight write (such as concurrent direct uploads), preventing TOCTOU races.
    /// Dispose the returned reservation once the write completes or fails.
    /// </summary>
    SpaceReservation ReserveSpace(long bytes);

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
}

public sealed class SpaceReservation : IDisposable
{
    private Action? _release;

    internal SpaceReservation(long remainingBytesBeforeReservation, Action release)
    {
        RemainingBytes = remainingBytesBeforeReservation;
        _release = release;
    }

    /// <summary>Bytes available before this reservation was applied.</summary>
    public long RemainingBytes { get; }

    public void Dispose()
    {
        Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
