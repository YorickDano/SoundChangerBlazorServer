using System.Diagnostics;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Core.Tenancy;

public sealed class UserWorkspace : IUserWorkspace
{
    private readonly TimeProvider _timeProvider;
    private readonly AudioService _audioService;
    private readonly WorkspaceStorage _storage;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly bool _ownsJobScheduler;
    private long _lastAccessedUtcTicks;
    private int _activeTabs;
    private int _closed;
    private int _processingJobState;
    private int _downloadJobState;

    public UserWorkspace(
        string workspaceKey,
        string rootPath,
        IYoutubeDownloader youtubeDownloader,
        TimeProvider? timeProvider = null,
        AudioLimitsOptions? limits = null,
        AudioJobScheduler? jobScheduler = null,
        Action<long, bool>? ensureGlobalCapacity = null,
        string? ownerClientIp = null)
    {
        Tenancy.WorkspaceKey.ThrowIfInvalid(workspaceKey);

        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);

        WorkspaceKey = workspaceKey;
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        OwnerClientIp = string.IsNullOrWhiteSpace(ownerClientIp) ? null : ownerClientIp.Trim();
        _timeProvider = timeProvider ?? TimeProvider.System;
        CreatedUtc = _timeProvider.GetUtcNow();
        _lastAccessedUtcTicks = CreatedUtc.UtcTicks;
        Limits = limits ?? new AudioLimitsOptions();
        _ownsJobScheduler = jobScheduler is null;
        _jobScheduler = jobScheduler ?? new AudioJobScheduler(Limits);

        var fullRootPath = Path.GetFullPath(rootPath);
        _audioService = new AudioService(fullRootPath, youtubeDownloader, this);
        _storage = new WorkspaceStorage(
            fullRootPath,
            Limits.GetQuotaBytes(IsGuest),
            Limits,
            _timeProvider,
            _audioService.GetReferencedPaths,
            ensureGlobalCapacity);

        _audioService.LibraryChanged += _storage.NotifyStorageChanged;
    }

    public string WorkspaceKey { get; }

    public string RootPath => _storage.RootPath;

    public IAudioService AudioService => _audioService;

    public bool IsGuest { get; }

    public DateTimeOffset CreatedUtc { get; }

    internal string? OwnerClientIp { get; }

    public DateTimeOffset LastAccessedUtc =>
        new(Interlocked.Read(ref _lastAccessedUtcTicks), TimeSpan.Zero);

    public int ActiveTabs => Volatile.Read(ref _activeTabs);

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public AudioLimitsOptions Limits { get; }

    public long QuotaBytes => _storage.QuotaBytes;

    public long CachedUsedBytes => _storage.CachedUsedBytes;

    internal long ReservedBytes => _storage.ReservedBytes;

    internal long CachedCommittedBytes => _storage.CachedCommittedBytes;

    public AudioJobState JobState => ComputeCombinedJobState();

    public int QueuedJobCount
    {
        get
        {
            if ((AudioJobState)Volatile.Read(ref _processingJobState) == AudioJobState.Queued)
            {
                return _jobScheduler.GetQueuedCount(AudioJobKind.Processing);
            }

            if ((AudioJobState)Volatile.Read(ref _downloadJobState) == AudioJobState.Queued)
            {
                return _jobScheduler.GetQueuedCount(AudioJobKind.Download);
            }

            return 0;
        }
    }

    public event Action? JobStateChanged;

    public event Action? StorageChanged
    {
        add => _storage.StorageChanged += value;
        remove => _storage.StorageChanged -= value;
    }

    public void MarkActive() =>
        Interlocked.Exchange(ref _lastAccessedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);

    public void OnTabOpened()
    {
        Interlocked.Increment(ref _activeTabs);
        MarkActive();
    }

    public void OnTabClosed()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeTabs);
            if (current <= 0)
            {
                break;
            }

            if (Interlocked.CompareExchange(ref _activeTabs, current - 1, current) == current)
            {
                break;
            }
        }

        MarkActive();
    }

    public string ReserveUniqueFileName(
        string baseName,
        Func<string, bool>? isPathInUse,
        params string[] extensions)
    {
        EnsureOpen();
        return _storage.ReserveUniqueFileName(baseName, isPathInUse, extensions);
    }

    public void ReservePaths(params string[] paths)
    {
        EnsureOpen();
        _storage.ReservePaths(paths);
    }

    public void ReleaseReservedPaths(params string[] paths) => _storage.ReleaseReservedPaths(paths);

    public IReadOnlySet<string> GetReservedPaths() => _storage.GetReservedPaths();

    public long GetUsedBytes() => _storage.GetUsedBytes();

    public FileCleanupResult DeleteUnusedFiles(TimeSpan minAge, long? bytesToFree = null) =>
        _storage.DeleteUnusedFiles(minAge, bytesToFree);

    public void EnsureSpaceAvailable(long requiredBytes)
    {
        EnsureOpen();
        _storage.EnsureSpaceAvailable(requiredBytes);
    }

    public void VerifyWithinQuota()
    {
        EnsureOpen();
        _storage.VerifyWithinQuota();
    }

    public SpaceReservation ReserveSpace(long bytes)
    {
        EnsureOpen();
        return _storage.ReserveSpace(bytes);
    }

    public void NotifyStorageChanged() => _storage.NotifyStorageChanged();

    public async Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        EnsureOpen();
        MarkActive();

        Func<CancellationToken, Task<T>> timedJob = ct =>
            AsyncTimeout.RunJobAsync(kind, Limits, job, ct);

        try
        {
            return await _jobScheduler
                .RunAsync(WorkspaceKey, kind, timedJob, state => SetJobState(kind, state), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            MarkActive();
        }
    }

    internal void Close()
    {
        Interlocked.Exchange(ref _closed, 1);
        _audioService.LibraryChanged -= _storage.NotifyStorageChanged;
        if (_ownsJobScheduler)
        {
            _jobScheduler.Dispose();
        }
    }

    private void EnsureOpen()
    {
        if (IsClosed)
        {
            throw AudioLimitExceededException.WorkspaceExpired();
        }
    }

    private ref int GetJobStateSlot(AudioJobKind kind) =>
        ref (kind == AudioJobKind.Download ? ref _downloadJobState : ref _processingJobState);

    private AudioJobState ComputeCombinedJobState()
    {
        var processing = (AudioJobState)Volatile.Read(ref _processingJobState);
        var download = (AudioJobState)Volatile.Read(ref _downloadJobState);

        if (processing == AudioJobState.Queued || download == AudioJobState.Queued)
        {
            return AudioJobState.Queued;
        }

        if (processing == AudioJobState.Running || download == AudioJobState.Running)
        {
            return AudioJobState.Running;
        }

        return AudioJobState.Idle;
    }

    private void SetJobState(AudioJobKind kind, AudioJobState state)
    {
        ref var slot = ref GetJobStateSlot(kind);
        if (Interlocked.Exchange(ref slot, (int)state) != (int)state)
        {
            RaiseJobStateChangedSafely();
        }
    }

    private void RaiseJobStateChangedSafely()
    {
        var handler = JobStateChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UserWorkspace.JobStateChanged subscriber threw: {ex.Message}");
        }
    }
}
