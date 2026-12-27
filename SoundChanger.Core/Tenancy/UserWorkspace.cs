using Microsoft.Extensions.Logging;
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
    private readonly ILogger<UserWorkspace> _logger;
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
        TimeProvider timeProvider,
        AudioLimitsOptions limits,
        ILoggerFactory loggerFactory,
        Action<long, bool>? ensureGlobalCapacity = null,
        string? ownerClientIp = null)
    {
        Tenancy.WorkspaceKey.ThrowIfInvalid(workspaceKey);

        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);
        ArgumentNullException.ThrowIfNull(jobScheduler);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        WorkspaceKey = workspaceKey;
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        OwnerClientIp = string.IsNullOrWhiteSpace(ownerClientIp) ? null : ownerClientIp.Trim();
        OwnerClientNetwork = ClientNetwork.FromNormalizedIp(OwnerClientIp);
        _timeProvider = timeProvider;
        _logger = loggerFactory.CreateLogger<UserWorkspace>();
        CreatedUtc = _timeProvider.GetUtcNow();
        _lastAccessedUtcTicks = CreatedUtc.UtcTicks;
        Limits = limits;
        _jobScheduler = jobScheduler;
        _jobStore = new WorkspaceJobStore(Limits, _timeProvider, RaiseChanged);
        CloseToken = _closeCts.Token;

        var fullRootPath = Path.GetFullPath(rootPath);
        _library = new AudioLibrary(_timeProvider, () =>
        {
            if (!IsClosed)
            {
                _storage?.NotifyStorageChanged();
            }
        });
        _audioService = new AudioService(_library, youtubeDownloader, this, loggerFactory.CreateLogger<AudioService>());
        _storage = new WorkspaceStorage(
            fullRootPath,
            Limits.GetQuotaBytes(IsGuest),
            Limits,
            _timeProvider,
            _library.GetReferencedPaths,
            onChanged: RaiseChanged,
            ensureGlobalCapacity);
    }

    public string WorkspaceKey { get; }

    public string RootPath => _storage.RootPath;

    internal AudioLibrary Library => _library;

    public AudioService AudioService => _audioService;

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

    public event Action? Changed;

    public IReadOnlyList<AudioJobSnapshot> GetJobs() => _jobStore.GetJobs();

    public bool CancelJob(Guid jobId) => _jobStore.CancelJob(jobId);

    public bool DismissJob(Guid jobId) => _jobStore.DismissJob(jobId);

    public int ClearFinishedJobs() => _jobStore.ClearFinishedJobs();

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
                    clientKey: IsGuest ? "ip:" + ClientKey.For(OwnerClientIp) : null)
                .ConfigureAwait(false);
        }
        finally
        {
            MarkActive();
        }
    }

    public StagingArea OpenStaging(long reserveBytes)
    {
        EnsureOpen();
        return OpenStagingCore(reserveBytes);
    }

    private StagingArea OpenStagingCore(long reserveBytes)
    {
        var stagingDir = Path.Combine(RootPath, WorkspaceStorage.StagingFolderName, Guid.NewGuid().ToString("N"));
        var reservation = _storage.ReserveWrite(reserveBytes, stagingDir);
        try
        {
            Directory.CreateDirectory(stagingDir);
            return new StagingArea(stagingDir, reservation, _storage.NotifyStorageChanged);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    public async Task<AudioFile> WriteNewFileAsync(
        WriteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Template);
        ArgumentNullException.ThrowIfNull(request.Produce);

        if (request.AllowSealedWorkspace)
        {
            EnsureOpen();
        }
        else
        {
            EnsureAcceptingNewWork();
        }

        using var pins = request.PinnedInputs.Count > 0
            ? _storage.ReserveWrite(0, [.. request.PinnedInputs])
            : null;

        if (request.Staging is null)
        {
            // Fail fast before waiting in the job queue.
            _storage.EnsureSpaceAvailable(request.EstimatedBytes);
        }

        var staging = request.Staging;
        try
        {
            async Task<ProducedFile> Body(CancellationToken ct)
            {
                using var extra = request.Staging is not null && request.EstimatedBytes > 0
                    ? _storage.ReserveWrite(request.EstimatedBytes)
                    : null;
                staging ??= OpenStagingCore(request.EstimatedBytes);

                var produced = await request.Produce(staging, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(produced.Path))
                {
                    throw new InvalidOperationException("Producer returned an empty path.");
                }

                var fullProduced = Path.GetFullPath(produced.Path);
                if (!WorkspacePathGuard.IsWithinRoot(staging.DirectoryPath, fullProduced) || !File.Exists(fullProduced))
                {
                    throw new InvalidOperationException("Producer returned a path outside its staging directory.");
                }

                if (produced.RetainedSourcePath is { } retained)
                {
                    var fullRetained = Path.GetFullPath(retained);
                    if (!WorkspacePathGuard.IsWithinRoot(staging.DirectoryPath, fullRetained) || !File.Exists(fullRetained))
                    {
                        throw new InvalidOperationException("Producer returned a retained source path outside its staging directory.");
                    }
                }

                // Release upfront byte estimates before verifying actual on-disk usage
                // so written files are not double-counted against workspace quota.
                staging.ReleaseBytes();
                extra?.ReleaseBytes();
                _storage.VerifyWithinQuota();
                return produced;
            }

            var result = request.JobKind is { } kind
                ? await RunJobAsync(kind, Body, cancellationToken).ConfigureAwait(false)
                : await Body(cancellationToken).ConfigureAwait(false);

        // Post-job probe, validation, and registration use CancellationToken.None so a caller
        // navigating away right after a finished job never loses or orphans the output (CORE-13).
        var template = result.Template ?? request.Template;
        var resolvedInfo = result.Info
            ?? await MediaProbe.ProbeAsync(result.Path, _logger, CancellationToken.None)
                .ConfigureAwait(false);

            request.ValidateAfterProbe?.Invoke(result.Path, resolvedInfo);

            var committed = CommitFiles(
                [new CommitItem(result.Path, template with { Id = 0, CreatedAt = default }, resolvedInfo, result.RetainedSourcePath)],
                register: items => [_library.Add(items[0])],
                skipFailed: false);

            return committed[0];
        }
        finally
        {
            staging?.Dispose();
        }
    }

    internal IReadOnlyList<AudioFile> CommitFiles(
        IReadOnlyList<CommitItem> items,
        Func<IReadOnlyList<AudioFile>, IReadOnlyList<AudioFile>> register,
        bool skipFailed,
        Func<CommitItem, (bool Proceed, IDisposable? Scope)>? beforeItemMove = null,
        Action<CommitItem, Exception>? onItemFailed = null,
        Action<CommitItem, AudioFile>? onItemMoved = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(register);

        if (items.Count == 0)
        {
            return [];
        }

        Directory.CreateDirectory(RootPath);

        var reservations = new List<WriteReservation>(items.Count);
        var movedEntries = new List<(CommitItem Item, string DestinationPath, string? RetainedDestinationPath)>(items.Count);
        var finalized = new List<AudioFile>(items.Count);
        var registerAttempted = false;
        var registeredSuccessfully = false;

        try
        {
            foreach (var item in items)
            {
                IDisposable? itemScope = null;
                if (beforeItemMove is not null)
                {
                    var (proceed, scope) = beforeItemMove(item);
                    if (!proceed)
                    {
                        scope?.Dispose();
                        continue;
                    }

                    itemScope = scope;
                }

                using (itemScope)
                {
                    var sourceExt = Path.GetExtension(item.SourcePath).ToLowerInvariant();
                    var ext = string.IsNullOrWhiteSpace(sourceExt)
                        ? item.Template.Extension.ToLowerInvariant()
                        : sourceExt;
                    var baseName = !string.IsNullOrWhiteSpace(item.Template.FileNameWithoutExtension)
                        ? item.Template.FileNameWithoutExtension
                        : Path.GetFileNameWithoutExtension(item.SourcePath);
                    if (string.IsNullOrWhiteSpace(baseName))
                    {
                        baseName = "audio";
                    }

                    var extensions = item.RetainedSourcePath is null
                        ? new[] { ext }
                        : new[] { ext, AudioFile.RetainedSourceExtension };
                    var (uniqueBaseName, nameReservation) = _storage.ReserveUniqueFileName(baseName, extensions);
                    reservations.Add(nameReservation);

                    var destinationPath = Path.Combine(RootPath, uniqueBaseName + ext);
                    try
                    {
                        if (item.RetainedSourcePath is null)
                        {
                            StorageFileHelper.MoveOrCopyFile(item.SourcePath, destinationPath);
                        }
                        else
                        {
                            StorageFileHelper.MovePlaybackPair(item.SourcePath, destinationPath, item.RetainedSourcePath);
                        }
                    }
                    catch (Exception ex) when (skipFailed && ex is not OutOfMemoryException)
                    {
                        if (item.RetainedSourcePath is null)
                        {
                            StorageFileHelper.TryDeleteFile(destinationPath);
                        }

                        reservations.Remove(nameReservation);
                        nameReservation.Dispose();
                        onItemFailed?.Invoke(item, ex);
                        continue;
                    }
                    catch
                    {
                        if (item.RetainedSourcePath is null)
                        {
                            StorageFileHelper.TryDeleteFile(destinationPath);
                        }

                        throw;
                    }

                    var retainedDestination = item.RetainedSourcePath is not null
                        ? Path.ChangeExtension(destinationPath, AudioFile.RetainedSourceExtension)
                        : null;
                    movedEntries.Add((item, destinationPath, retainedDestination));

                    var fileFinalized = item.Template with
                    {
                        DirectoryPath = RootPath,
                        FileNameWithoutExtension = uniqueBaseName,
                        Extension = ext,
                        SizeBytes = new FileInfo(destinationPath).Length,
                        Duration = item.Info?.Duration is { Ticks: > 0 } d ? d : item.Template.Duration,
                        SampleRateHz = item.Info?.SampleRateHz is > 0 ? item.Info.Value.SampleRateHz : item.Template.SampleRateHz,
                        Channels = item.Info?.Channels is > 0 ? item.Info.Value.Channels : item.Template.Channels
                    };

                    onItemMoved?.Invoke(item, fileFinalized);
                    finalized.Add(fileFinalized);
                }
            }

            if (finalized.Count == 0)
            {
                return [];
            }

            // Reference before release: register while name reservations are still active (CORE-05).
            registerAttempted = true;
            var registered = register(finalized);
            MarkActive();
            registeredSuccessfully = true;
            return registered;
        }
        catch
        {
            if (skipFailed)
            {
                if (!registerAttempted && finalized.Count > 0)
                {
                    try
                    {
                        register(finalized);
                        MarkActive();
                        registeredSuccessfully = true;
                    }
                    catch (Exception registerEx)
                    {
                        _logger.LogWarning(
                            "Failed to register partially moved files after migration error: {ExceptionType}",
                            registerEx.GetType().Name);
                    }
                }

                if (!registeredSuccessfully)
                {
                    TryRollbackMovedFiles(movedEntries);
                }
            }
            else
            {
                var referenced = _library.GetReferencedPaths();
                var deletedAny = false;
                foreach (var entry in movedEntries)
                {
                    if (!referenced.Contains(Path.GetFullPath(entry.DestinationPath))
                        && StorageFileHelper.TryDeleteFile(entry.DestinationPath))
                    {
                        deletedAny = true;
                    }

                    if (entry.RetainedDestinationPath is not null
                        && !referenced.Contains(Path.GetFullPath(entry.RetainedDestinationPath))
                        && StorageFileHelper.TryDeleteFile(entry.RetainedDestinationPath))
                    {
                        deletedAny = true;
                    }
                }

                if (deletedAny)
                {
                    _storage.NotifyStorageChanged();
                }
            }

            throw;
        }
        finally
        {
            foreach (var reservation in reservations)
            {
                reservation.Dispose();
            }
        }
    }

    private void TryRollbackMovedFiles(
        List<(CommitItem Item, string DestinationPath, string? RetainedDestinationPath)> movedEntries)
    {
        var referenced = _library.GetReferencedPaths();
        var movedBackAny = false;
        foreach (var entry in movedEntries)
        {
            if (referenced.Contains(Path.GetFullPath(entry.DestinationPath)))
            {
                continue;
            }

            try
            {
                if (entry.RetainedDestinationPath is not null && entry.Item.RetainedSourcePath is not null)
                {
                    StorageFileHelper.MovePlaybackPair(
                        entry.DestinationPath,
                        entry.Item.SourcePath,
                        entry.RetainedDestinationPath);
                    movedBackAny = true;
                }
                else if (File.Exists(entry.DestinationPath) && !File.Exists(entry.Item.SourcePath))
                {
                    File.Move(entry.DestinationPath, entry.Item.SourcePath);
                    movedBackAny = true;
                }
            }
            catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    "Could not roll back moved guest file ({File}): {ExceptionType}",
                    LogRedaction.Summarize(Path.GetFileName(entry.DestinationPath)),
                    rollbackEx.GetType().Name);
            }
        }

        if (movedBackAny)
        {
            _storage.NotifyStorageChanged();
        }
    }

    internal void Close(WorkspaceCloseReason reason)
    {
        if (Interlocked.Exchange(ref _closed, (int)reason) != 0)
        {
            return;
        }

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
            InvokeIsolated(Closed, reason, nameof(Closed));
        }
    }

    internal void NotifyMoved() =>
        InvokeIsolated(Moved, nameof(Moved));

    private void RaiseChanged() =>
        InvokeIsolated(Changed, nameof(Changed));

    private void InvokeIsolated(Action? handlers, string eventName) =>
        InvokeIsolated(handlers, eventName, static handler => ((Action)handler)());

    private void InvokeIsolated<T>(Action<T>? handlers, T arg, string eventName) =>
        InvokeIsolated(handlers, eventName, handler => ((Action<T>)handler)(arg));

    private void InvokeIsolated(Delegate? handlers, string eventName, Action<Delegate> invoke)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                invoke(handler);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("{EventName} subscriber threw: {ExceptionType}", eventName, ex.GetType().Name);
            }
        }
    }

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

            RaiseChanged();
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
