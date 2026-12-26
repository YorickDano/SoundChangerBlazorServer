using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

public sealed class UserWorkspace : IUserWorkspace
{
    private readonly TimeProvider _timeProvider;
    private readonly AudioLibrary _library;
    private readonly AudioService _audioService;
    private readonly WorkspaceStorage _storage;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly WorkspaceJobStore _jobStore;
    private readonly CancellationTokenSource _closeCts = new();
    private readonly Lock _laneIdleLock = new();
    private TaskCompletionSource? _processingIdleWaiter;
    private TaskCompletionSource? _downloadIdleWaiter;
    private long _lastAccessedUtcTicks;
    private int _activeTabs;
    private int _closed;
    private int _sealedForAdoption;
    private int _processingJobState;
    private int _downloadJobState;
    private GuestAdoptionResult? _adoptionNotice;

    public UserWorkspace(
        string workspaceKey,
        string rootPath,
        IYoutubeDownloader youtubeDownloader,
        AudioJobScheduler jobScheduler,
        TimeProvider? timeProvider = null,
        AudioLimitsOptions? limits = null,
        Action<long, bool>? ensureGlobalCapacity = null,
        string? ownerClientIp = null)
    {
        Tenancy.WorkspaceKey.ThrowIfInvalid(workspaceKey);

        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);
        ArgumentNullException.ThrowIfNull(jobScheduler);

        WorkspaceKey = workspaceKey;
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        OwnerClientIp = string.IsNullOrWhiteSpace(ownerClientIp) ? null : ownerClientIp.Trim();
        OwnerClientNetwork = ClientNetwork.FromNormalizedIp(OwnerClientIp);
        _timeProvider = timeProvider ?? TimeProvider.System;
        CreatedUtc = _timeProvider.GetUtcNow();
        _lastAccessedUtcTicks = CreatedUtc.UtcTicks;
        Limits = limits ?? new AudioLimitsOptions();
        _jobScheduler = jobScheduler;
        _jobStore = new WorkspaceJobStore(Limits, _timeProvider);
        CloseToken = _closeCts.Token;

        var fullRootPath = Path.GetFullPath(rootPath);
        _library = new AudioLibrary(_timeProvider);
        _audioService = new AudioService(fullRootPath, _library, youtubeDownloader, this);
        _storage = new WorkspaceStorage(
            fullRootPath,
            Limits.GetQuotaBytes(IsGuest),
            Limits,
            _timeProvider,
            _library.GetReferencedPaths,
            ensureGlobalCapacity);

        _library.Changed += _storage.NotifyStorageChanged;
    }

    public string WorkspaceKey { get; }

    public string RootPath => _storage.RootPath;

    internal AudioLibrary Library => _library;

    public IAudioService AudioService => _audioService;

    internal AudioService AudioServiceInternal => _audioService;

    public bool IsGuest { get; }

    public DateTimeOffset CreatedUtc { get; }

    internal string? OwnerClientIp { get; }
    internal string? OwnerClientNetwork { get; }

    public DateTimeOffset LastAccessedUtc =>
        new(Interlocked.Read(ref _lastAccessedUtcTicks), TimeSpan.Zero);

    public int ActiveTabs => Volatile.Read(ref _activeTabs);

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    internal bool IsSealedForAdoption => Volatile.Read(ref _sealedForAdoption) != 0;

    internal bool HasWorkInFlight => JobState != AudioJobState.Idle || HasReservedPaths || HasActiveJobs;

    public bool HasActiveJobs => _jobStore.HasActiveJobs;

    internal WorkspaceJobStore JobStore => _jobStore;

    internal CancellationToken CloseToken { get; }

    public GuestAdoptionResult? AdoptionNotice => Volatile.Read(ref _adoptionNotice);

    public AudioLimitsOptions Limits { get; }

    public long QuotaBytes => _storage.QuotaBytes;

    public long CachedUsedBytes => _storage.CachedUsedBytes;

    public bool HasReservedPaths => _storage.HasReservedPaths;

    internal long ReservedBytes => _storage.ReservedBytes;

    internal long IncomingTransfers => _storage.IncomingTransfers;

    internal WriteReservation ReserveTransfer(long bytes)
    {
        EnsureOpen();
        return _storage.ReserveTransfer(bytes);
    }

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

    public event Action? JobsChanged
    {
        add => _jobStore.JobsChanged += value;
        remove => _jobStore.JobsChanged -= value;
    }

    public IReadOnlyList<AudioJobSnapshot> GetJobs() => _jobStore.GetJobs();

    public bool CancelJob(Guid jobId) => _jobStore.CancelJob(jobId);

    public bool DismissJob(Guid jobId) => _jobStore.DismissJob(jobId);

    public int ClearFinishedJobs() => _jobStore.ClearFinishedJobs();

    public event Action? StorageChanged
    {
        add => _storage.StorageChanged += value;
        remove => _storage.StorageChanged -= value;
    }

    public event Action? Moved;
    public event Action<WorkspaceCloseReason>? Closed;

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

    public (string BaseName, WriteReservation Reservation) ReserveUniqueFileName(
        string baseName,
        params string[] extensions)
    {
        EnsureOpen();
        return _storage.ReserveUniqueFileName(baseName, extensions);
    }

    public WriteReservation ReserveWrite(long bytes, params string[] paths)
    {
        EnsureOpen();
        return _storage.ReserveWrite(bytes, paths);
    }

    public bool IsPathReserved(string fullPath) => _storage.IsPathReserved(fullPath);

    internal IReadOnlySet<string> GetReservedPaths() => _storage.GetReservedPaths();

    internal long GetUsedBytes() => _storage.GetUsedBytes();

    internal FileCleanupResult DeleteUnusedFiles(TimeSpan minAge, long? bytesToFree = null) =>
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

    public void NotifyStorageChanged() => _storage.NotifyStorageChanged();

    /// <summary>Entry gate for new user operations; in-flight work is not affected.</summary>
    public void EnsureAcceptingNewWork()
    {
        EnsureOpen();
        if (IsSealedForAdoption)
        {
            throw UserFacingException.WorkspaceMoving();
        }
    }

    internal void SealForAdoption() => Interlocked.Exchange(ref _sealedForAdoption, 1);

    internal void UnsealAfterFailedAdoption() => Interlocked.Exchange(ref _sealedForAdoption, 0);

    internal void ApplyAdoptionNotice(GuestAdoptionResult result)
    {
        var sanitized = SanitizeAdoptionNotice(result)!;

        while (true)
        {
            var current = Volatile.Read(ref _adoptionNotice);
            GuestAdoptionResult? next;

            if (sanitized.Status == GuestAdoptionStatus.NothingToAdopt)
            {
                if (current?.Status != GuestAdoptionStatus.Deferred)
                {
                    return;
                }

                next = null;
            }
            else if (sanitized.RequiresAttention)
            {
                next = sanitized;
            }
            else if (sanitized.FilesMoved > 0 && current?.Status == GuestAdoptionStatus.Deferred)
            {
                next = sanitized;
            }
            else
            {
                if (current is null)
                {
                    return;
                }

                next = null;
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _adoptionNotice, next, current), current))
            {
                NotifyStorageChanged();
                return;
            }
        }
    }

    public void DismissAdoptionNotice()
    {
        Volatile.Write(ref _adoptionNotice, null);
        NotifyStorageChanged();
    }

    private static GuestAdoptionResult? SanitizeAdoptionNotice(GuestAdoptionResult? notice) =>
        notice is null || notice.NotifyMovedCallback is null
            ? notice
            : notice with { NotifyMovedCallback = null };

    public async Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (AudioJobKind.Processing or AudioJobKind.Download))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Peaks jobs are unscoped; use WaveformPeaksService.");
        }

        ArgumentNullException.ThrowIfNull(job);
        EnsureOpen();
        MarkActive();

        Func<CancellationToken, Task<T>> timedJob = ct =>
            AsyncTimeout.RunJobAsync(kind, Limits, job, ct);

        try
        {
            return await _jobScheduler
                .RunAsync(WorkspaceKey, kind, timedJob, state => SetJobState(kind, state), cancellationToken,
                    clientKey: IsGuest ? "ip:" + (OwnerClientIp ?? UserWorkspaceManager.UnknownClientIpKey) : null)
                .ConfigureAwait(false);
        }
        finally
        {
            MarkActive();
        }
    }

    public async Task<AudioFile> RenderNewFileAsync(
        AudioFile target,
        long estimatedBytes,
        AudioJobKind kind,
        Func<string, CancellationToken, Task<AudioMediaInfo?>> render,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(render);
        EnsureOpen();

        // Fail fast before waiting in the job queue.
        _storage.EnsureSpaceAvailable(estimatedBytes);

        var (uniqueBaseName, outputPathReservation) = _storage.ReserveUniqueFileName(
            target.FileNameWithoutExtension,
            target.Extension);

        using (outputPathReservation)
        {
            var outputPath = Path.Combine(RootPath, uniqueBaseName + target.Extension);
            try
            {
                var renderedInfo = await RunJobAsync(kind, async ct =>
                {
                    using var byteReservation = _storage.ReserveWrite(estimatedBytes);
                    Directory.CreateDirectory(RootPath);

                    var info = await render(outputPath, ct).ConfigureAwait(false);

                    // Release the upfront byte estimate before verifying actual on-disk usage
                    // so the written file is not double-counted against the workspace quota.
                    byteReservation.ReleaseBytes();
                    _storage.VerifyWithinQuota();
                    return info;
                }, cancellationToken).ConfigureAwait(false);

                // Post-job stat, probe, and registration use CancellationToken.None so a caller
                // navigating away right after a finished render never loses or orphans the output.
                var resolvedInfo = renderedInfo;
                if (resolvedInfo is null && target.Duration <= TimeSpan.Zero)
                {
                    resolvedInfo = await MediaProbe.ProbeAsync(outputPath, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                var finalized = target with
                {
                    Id = 0,
                    CreatedAt = default,
                    DirectoryPath = RootPath,
                    FileNameWithoutExtension = uniqueBaseName,
                    SizeBytes = new FileInfo(outputPath).Length,
                    Duration = resolvedInfo?.Duration is { Ticks: > 0 } d ? d : target.Duration,
                    SampleRateHz = resolvedInfo?.SampleRateHz is > 0 ? resolvedInfo.Value.SampleRateHz : target.SampleRateHz,
                    Channels = resolvedInfo?.Channels is > 0 ? resolvedInfo.Value.Channels : target.Channels
                };

                // Reference before release: add to library while outputPathReservation is still active.
                return _library.Add(finalized);
            }
            catch
            {
                if (StorageFileHelper.TryDeleteFile(outputPath))
                {
                    _storage.NotifyStorageChanged();
                }

                throw;
            }
        }
    }

    internal void Close(WorkspaceCloseReason reason)
    {
        if (Interlocked.Exchange(ref _closed, (int)reason) != 0)
        {
            return;
        }

        _library.Changed -= _storage.NotifyStorageChanged;

        if (reason != WorkspaceCloseReason.Moved)
        {
            _closeCts.Cancel();
            _jobStore.CancelAll();
        }

        ReleaseLaneIdleWaiters();
    }

    internal void NotifyClosed()
    {
        var reason = (WorkspaceCloseReason)Volatile.Read(ref _closed);
        if (reason is WorkspaceCloseReason.Expired or WorkspaceCloseReason.Evicted)
        {
            SafeEvents.Raise(Closed, reason, "UserWorkspace.Closed");
        }
    }

    internal void NotifyMoved() =>
        SafeEvents.Raise(Moved, "UserWorkspace.Moved");

    /// <summary>Checks that the workspace is open (without rejecting adoption-sealed workspaces).</summary>
    internal void EnsureOpen()
    {
        if (IsClosed)
        {
            throw UserFacingException.WorkspaceExpired();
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
            _jobStore.SetLaneSchedulerState(kind, state);
            if (state == AudioJobState.Idle)
            {
                SignalLaneIdle(kind);
            }

            SafeEvents.Raise(JobStateChanged, "UserWorkspace.JobStateChanged");
        }
    }

    internal Task WaitForLaneIdleAsync(AudioJobKind kind, CancellationToken cancellationToken)
    {
        if ((AudioJobState)Volatile.Read(ref GetJobStateSlot(kind)) == AudioJobState.Idle)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource waiter;
        lock (_laneIdleLock)
        {
            if ((AudioJobState)Volatile.Read(ref GetJobStateSlot(kind)) == AudioJobState.Idle)
            {
                return Task.CompletedTask;
            }

            ref var field = ref (kind == AudioJobKind.Download ? ref _downloadIdleWaiter : ref _processingIdleWaiter);
            waiter = field ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return waiter.Task.WaitAsync(cancellationToken);
    }

    private void SignalLaneIdle(AudioJobKind kind)
    {
        TaskCompletionSource? waiter;
        lock (_laneIdleLock)
        {
            ref var field = ref (kind == AudioJobKind.Download ? ref _downloadIdleWaiter : ref _processingIdleWaiter);
            waiter = field;
            field = null;
        }

        waiter?.TrySetResult();
    }

    private void ReleaseLaneIdleWaiters()
    {
        TaskCompletionSource? processing;
        TaskCompletionSource? download;
        lock (_laneIdleLock)
        {
            processing = _processingIdleWaiter;
            download = _downloadIdleWaiter;
            _processingIdleWaiter = null;
            _downloadIdleWaiter = null;
        }

        processing?.TrySetResult();
        download?.TrySetResult();
    }
}
