using Microsoft.Extensions.Logging;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

public sealed partial class UserWorkspace : IUserWorkspace
{
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<UserWorkspace> _logger;
    private readonly AudioLibrary _library;
    private readonly AudioService _audioService;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly WorkspaceJobStore _jobStore;
    private readonly CancellationTokenSource _closeCts = new();
    private readonly Lock _capacityLock;
    private readonly Lock _laneIdleLock = new();
    private readonly HashSet<Guid> _waitingUploads = [];
    private TaskCompletionSource? _processingIdleWaiter;
    private TaskCompletionSource? _downloadIdleWaiter;
    private long _lastAccessedUtcTicks;
    private int _activeTabs;
    private int _closed;
    private int _sealedForAdoption;
    private int _processingJobState;
    private int _downloadJobState;
    private GuestAdoptionResult? _adoptionNotice;

    internal UserWorkspace(
        string workspaceKey,
        string rootPath,
        IYoutubeDownloader youtubeDownloader,
        AudioJobScheduler jobScheduler,
        TimeProvider timeProvider,
        AudioLimitsOptions limits,
        ILoggerFactory loggerFactory,
        IStorageBudget? storageBudget = null,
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

        RootPath = Path.GetFullPath(rootPath);
        QuotaBytes = Limits.GetQuotaBytes(IsGuest);
        _storageBudget = storageBudget;
        _capacityLock = storageBudget?.CapacityLock ?? new Lock();
        _library = new AudioLibrary(_timeProvider, () =>
        {
            if (!IsClosed)
            {
                RaiseChanged();
            }
        });
        _audioService = new AudioService(_library, youtubeDownloader, this, loggerFactory.CreateLogger<AudioService>());
    }

    public string WorkspaceKey { get; }

    internal AudioLibrary Library => _library;

    internal TimeProvider Clock => _timeProvider;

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

    public bool HasWorkInFlight => JobState != AudioJobState.Idle || HasReservedPaths || HasActiveJobs;

    internal bool HasActiveJobs => _jobStore.HasActiveJobs;

    internal WorkspaceJobStore JobStore => _jobStore;

    internal CancellationToken CloseToken { get; }

    public GuestAdoptionResult? AdoptionNotice => Volatile.Read(ref _adoptionNotice);

    public AudioLimitsOptions Limits { get; }

    public AudioJobState JobState => ComputeCombinedJobState();

    public bool IsUploadWaiting(Guid uploadId)
    {
        lock (_laneIdleLock)
        {
            return _waitingUploads.Contains(uploadId);
        }
    }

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

    public IDisposable OpenTab()
    {
        lock (_reservationLock)
        {
            EnsureOpen();
            Interlocked.Increment(ref _activeTabs);
            MarkActive();
        }
        return new Tab(this);
    }

    private sealed class Tab(UserWorkspace workspace) : IDisposable
    {
        private UserWorkspace? _owner = workspace;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } owner)
            {
                owner.MarkActive();
                Interlocked.Decrement(ref owner._activeTabs);
            }
        }
    }

    /// <summary>Entry gate for new user operations; in-flight work is not affected.</summary>
    internal void EnsureAcceptingNewWork()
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
                RaiseChanged();
                return;
            }
        }
    }

    public void DismissAdoptionNotice()
    {
        Volatile.Write(ref _adoptionNotice, null);
        RaiseChanged();
    }

    private static GuestAdoptionResult? SanitizeAdoptionNotice(GuestAdoptionResult? notice) =>
        notice is null || notice.NotifyMovedCallback is null
            ? notice
            : notice with { NotifyMovedCallback = null };

    internal async Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default,
        Guid? uploadId = null)
    {
        if (kind is not (AudioJobKind.Processing or AudioJobKind.Download))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Peaks jobs are unscoped; use WaveformPeaksService.");
        }

        ArgumentNullException.ThrowIfNull(job);
        EnsureOpen();
        MarkActive();

        Func<CancellationToken, Task<T>> timedJob = ct =>
            AsyncTimeout.RunJobAsync(kind, Limits, job, ct, _timeProvider);

        try
        {
            return await _jobScheduler
                .RunAsync(WorkspaceKey, kind, timedJob, state => SetJobState(kind, state, uploadId), cancellationToken,
                    clientKey: IsGuest ? "ip:" + ClientKey.For(OwnerClientIp) : null)
                .ConfigureAwait(false);
        }
        finally
        {
            MarkActive();
        }
    }

    /// <summary>Reserves capacity and the directory path before creating the staging area.</summary>
    internal StagingArea OpenStaging(long reserveBytes)
    {
        EnsureOpen();
        var stagingDir = Path.Combine(RootPath, StagingFolderName, Guid.NewGuid().ToString("N"));
        var reservation = ReserveWrite(reserveBytes, stagingDir);
        try
        {
            Directory.CreateDirectory(stagingDir);
            return new StagingArea(stagingDir, reservation);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Pins inputs, checks capacity before queueing and adjusts the reservation after production.
    /// The staging and final paths stay protected through validation and library registration.
    /// </summary>
    internal async Task<AudioFile> WriteNewFileAsync(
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
            ? ReserveWrite(0, [.. request.PinnedInputs])
            : null;

        if (request.Staging is null)
        {
            // Fail fast before waiting in the job queue.
            EnsureCanFit(request.EstimatedBytes);
        }

        var staging = request.Staging;
        try
        {
            async Task<ProducedFile> Body(CancellationToken ct)
            {
                if (staging is null)
                {
                    staging = OpenStaging(request.EstimatedBytes);
                }
                else if (request.EstimatedBytes > 0)
                {
                    staging.ReserveAdditionalBytes(request.EstimatedBytes);
                }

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

                staging.AdjustToActualSize();
                return produced;
            }

            var result = request.JobKind switch
            {
                AudioJobKind.Processing when request.UploadId is { } uploadId =>
                    await RunUploadTranscodeAsync(uploadId, Body, cancellationToken).ConfigureAwait(false),
                { } kind => await RunJobAsync(kind, Body, cancellationToken).ConfigureAwait(false),
                null => await Body(cancellationToken).ConfigureAwait(false)
            };

            // Post-job probe, validation, and registration use CancellationToken.None so a caller
            // navigating away right after a finished job never loses or orphans the output (CORE-13).
            var template = result.Template ?? request.Template;
            var resolvedInfo = result.Info
                ?? await MediaProbe.ProbeAsync(result.Path, _logger, CancellationToken.None)
                    .ConfigureAwait(false);

            request.ValidateAfterProbe?.Invoke(result.Path, resolvedInfo);

            var committed = CommitFiles(
                [new CommitItem(result.Path, template with { Id = 0, CreatedAt = default }, resolvedInfo, result.RetainedSourcePath)],
                register: items => [RegisterWrite(items[0], staging!.Reservation)],
                skipFailed: false);

            return committed[0];
        }
        finally
        {
            staging?.Dispose();
        }
    }

    // Retry admission here, before WriteNewFileAsync disposes the uploaded bytes.
    // The two-minute budget applies to waiting only. Once admitted, the normal job timeout applies.
    private async Task<ProducedFile> RunUploadTranscodeAsync(
        Guid uploadId,
        Func<CancellationToken, Task<ProducedFile>> produce,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2), _timeProvider);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var waitToken = request.Token;

        Task<ProducedFile> Start(CancellationToken jobToken)
        {
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            return produce(jobToken);
        }

        try
        {
            while (true)
            {
                var idle = WaitForLaneIdleAsync(AudioJobKind.Processing, waitToken);
                if (!idle.IsCompletedSuccessfully)
                {
                    SetUploadWaiting(uploadId, true);
                }
                await idle.ConfigureAwait(false);
                waitToken.ThrowIfCancellationRequested();
                try
                {
                    return await RunJobAsync(AudioJobKind.Processing, Start, waitToken, uploadId).ConfigureAwait(false);
                }
                catch (UserFacingException ex) when (ex.IsWorkspaceBusy)
                {
                    // Idle is signalled just before the scheduler releases its workspace slot.
                    await Task.Delay(TimeSpan.FromMilliseconds(10), waitToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw UserFacingException.WorkspaceBusy();
        }
        finally
        {
            SetUploadWaiting(uploadId, false);
        }
    }

    private void SetUploadWaiting(Guid id, bool waiting)
    {
        bool changed;
        lock (_laneIdleLock)
        {
            changed = waiting ? _waitingUploads.Add(id) : _waitingUploads.Remove(id);
        }
        if (changed)
        {
            RaiseChanged();
        }
    }

    private AudioFile RegisterWrite(AudioFile track, WriteReservation reservation)
    {
        AudioFile result;
        bool added;
        lock (_capacityLock)
        {
            result = _library.AddWithoutNotification(track, out added);
            // Keep any staging leftovers charged and both paths pinned until cleanup.
            reservation.Adjust(reservation.Bytes - track.StorageBytes);
        }

        if (added)
        {
            _library.RaiseChanged();
        }

        return result;
    }

    internal IReadOnlyList<AudioFile> CommitFiles(
        IReadOnlyList<CommitItem> items,
        Func<IReadOnlyList<AudioFile>, IReadOnlyList<AudioFile>> register,
        bool skipFailed,
        Func<CommitItem, bool>? beforeItemMove = null,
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
                if (beforeItemMove is not null && !beforeItemMove(item))
                {
                    continue;
                }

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
                var (uniqueBaseName, nameReservation) = ReserveUniqueFileName(baseName, extensions);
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
                    RetainedSourceSizeBytes = retainedDestination is null ? 0 : new FileInfo(retainedDestination).Length,
                    Duration = item.Info?.Duration is { Ticks: > 0 } d ? d : item.Template.Duration,
                    SampleRateHz = item.Info?.SampleRateHz is > 0 ? item.Info.Value.SampleRateHz : item.Template.SampleRateHz,
                    Channels = item.Info?.Channels is > 0 ? item.Info.Value.Channels : item.Template.Channels
                };

                onItemMoved?.Invoke(item, fileFinalized);
                finalized.Add(fileFinalized);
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
                foreach (var entry in movedEntries)
                {
                    if (!referenced.Contains(Path.GetFullPath(entry.DestinationPath)))
                    {
                        StorageFileHelper.TryDeleteFile(entry.DestinationPath);
                    }

                    if (entry.RetainedDestinationPath is { } retained && !referenced.Contains(Path.GetFullPath(retained)))
                    {
                        StorageFileHelper.TryDeleteFile(retained);
                    }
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
                }
                else if (File.Exists(entry.DestinationPath) && !File.Exists(entry.Item.SourcePath))
                {
                    File.Move(entry.DestinationPath, entry.Item.SourcePath);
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
    }

    // Make the last eligibility check atomic with opening a tab or reserving a path or bytes.
    internal bool TryCloseIfIdle(WorkspaceCloseReason reason, WorkspaceCleanup cleanup)
    {
        lock (_reservationLock)
        lock (_quotaLock)
        {
            return !IsClosed && cleanup.CanRemove(this, reason)
                && Interlocked.CompareExchange(ref _closed, (int)reason, 0) == 0;
        }
    }

    internal bool TryMarkClosed(WorkspaceCloseReason reason) =>
        Interlocked.CompareExchange(ref _closed, (int)reason, 0) == 0;

    internal void Close(WorkspaceCloseReason reason)
    {
        if (TryMarkClosed(reason))
        {
            NotifyClosed();
        }
    }

    internal int NotifyClosed(bool forcedMove = false)
    {
        var reason = (WorkspaceCloseReason)Volatile.Read(ref _closed);
        var cancelled = 0;
        if (reason != WorkspaceCloseReason.Moved || forcedMove)
        {
            cancelled = _jobStore.CancelAll();
            _closeCts.Cancel();
        }

        ReleaseLaneIdleWaiters();
        if (reason is WorkspaceCloseReason.Expired or WorkspaceCloseReason.Evicted)
        {
            InvokeIsolated(Closed, reason, nameof(Closed));
        }

        return cancelled;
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

    private void SetJobState(AudioJobKind kind, AudioJobState state, Guid? uploadId)
    {
        if (uploadId is { } id)
        {
            SetUploadWaiting(id, state == AudioJobState.Queued);
        }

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
