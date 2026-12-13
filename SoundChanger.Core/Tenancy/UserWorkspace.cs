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
    private readonly AudioJobScheduler? _jobScheduler;
    private long _lastAccessedUtcTicks;
    private int _activeTabs;
    private int _processingJobState;
    private int _downloadJobState;

    public UserWorkspace(
        string workspaceKey,
        string rootPath,
        IYoutubeDownloader youtubeDownloader,
        TimeProvider? timeProvider = null,
        AudioLimitsOptions? limits = null,
        AudioJobScheduler? jobScheduler = null,
        Action<long>? ensureGlobalCapacity = null)
    {
        if (!Tenancy.WorkspaceKey.IsValid(workspaceKey))
        {
            throw new ArgumentException($"Invalid workspace key '{workspaceKey}'.", nameof(workspaceKey));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);

        WorkspaceKey = workspaceKey;
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastAccessedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        Limits = limits ?? new AudioLimitsOptions();
        _jobScheduler = jobScheduler;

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

    public DateTimeOffset LastAccessedUtc =>
        new(Interlocked.Read(ref _lastAccessedUtcTicks), TimeSpan.Zero);

    public int ActiveTabs => Volatile.Read(ref _activeTabs);

    public AudioLimitsOptions Limits { get; }

    public long QuotaBytes => _storage.QuotaBytes;

    public long CachedUsedBytes => _storage.CachedUsedBytes;

    public AudioJobState JobState => ComputeCombinedJobState();

    public int QueuedJobsInLane
    {
        get
        {
            if (_jobScheduler is null)
            {
                return 0;
            }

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
        params string[] extensions) =>
        _storage.ReserveUniqueFileName(baseName, isPathInUse, extensions);

    public void ReservePaths(params string[] paths) => _storage.ReservePaths(paths);

    public void ReleaseReservedPaths(params string[] paths) => _storage.ReleaseReservedPaths(paths);

    public IReadOnlyCollection<string> GetReservedPaths() => _storage.GetReservedPaths();

    public long GetUsedBytes() => _storage.GetUsedBytes();

    public FileCleanupResult DeleteUnusedFiles(TimeSpan minAge, long? bytesToFree = null) =>
        _storage.DeleteUnusedFiles(minAge, bytesToFree);

    public long EnsureSpaceAvailable(long requiredBytes) => _storage.EnsureSpaceAvailable(requiredBytes);

    public void VerifyWithinQuota() => _storage.VerifyWithinQuota();

    public SpaceReservation ReserveSpace(long bytes) => _storage.ReserveSpace(bytes);

    public void NotifyStorageChanged() => _storage.NotifyStorageChanged();

    public async Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        MarkActive();

        Func<CancellationToken, Task<T>> timedJob = ct =>
            AsyncTimeout.RunJobAsync(kind, Limits, job, ct);

        try
        {
            if (_jobScheduler is null)
            {
                ref var slot = ref GetJobStateSlot(kind);
                if (Interlocked.CompareExchange(
                        ref slot,
                        (int)AudioJobState.Running,
                        (int)AudioJobState.Idle) != (int)AudioJobState.Idle)
                {
                    throw new AudioJobRejectedException(AudioJobRejectedException.WorkspaceBusyMessage);
                }

                RaiseJobStateChangedSafely();
                try
                {
                    return await timedJob(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    SetJobState(kind, AudioJobState.Idle);
                }
            }

            return await _jobScheduler
                .RunAsync(WorkspaceKey, kind, timedJob, state => SetJobState(kind, state), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            MarkActive();
        }
    }

    public void Dispose()
    {
        _audioService.LibraryChanged -= _storage.NotifyStorageChanged;
        _audioService.Dispose();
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
