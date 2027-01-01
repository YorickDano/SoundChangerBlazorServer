using SoundChanger.Core.Models;
using SoundChanger.Core.Options;

namespace SoundChanger.Core.Jobs;

/// <summary>
/// Thread-safe per-workspace job registry, bounded per-lane FIFO queues,
/// history cap, cancellation, and throttled progress notifications.
/// </summary>
internal sealed class WorkspaceJobStore
{
    internal static readonly TimeSpan ProgressThrottleInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxReportedEta = TimeSpan.FromHours(1);

    private readonly Lock _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly Action _onChanged;
    private readonly int _maxPendingPerLane;
    private readonly int _maxHistory;
    private readonly LaneState _processing = new();
    private readonly LaneState _download = new();
    private readonly List<WorkspaceJobEntry> _entries = [];
    private int _activeCount;

    public WorkspaceJobStore(AudioLimitsOptions limits, TimeProvider timeProvider, Action? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _timeProvider = timeProvider;
        _onChanged = onChanged ?? (static () => { });
        _maxPendingPerLane = Math.Max(1, limits.MaxPendingJobsPerWorkspaceLane);
        _maxHistory = Math.Max(1, limits.MaxJobHistoryPerWorkspace);
    }

    public bool HasActiveJobs => Volatile.Read(ref _activeCount) > 0;

    public int MaxPendingPerLane => _maxPendingPerLane;

    public IReadOnlyList<AudioJobSnapshot> GetJobs()
    {
        List<AudioJobSnapshot> running = [];
        List<AudioJobSnapshot> queued = [];
        List<AudioJobSnapshot> terminal = [];

        lock (_sync)
        {
            foreach (var entry in _entries)
            {
                var snap = entry.ToSnapshot();
                switch (snap.Status)
                {
                    case AudioJobStatus.Running:
                        running.Add(snap);
                        break;
                    case AudioJobStatus.Queued:
                        queued.Add(snap);
                        break;
                    default:
                        terminal.Add(snap);
                        break;
                }
            }
        }

        terminal.Reverse();
        var result = new List<AudioJobSnapshot>(running.Count + queued.Count + terminal.Count);
        result.AddRange(running);
        result.AddRange(queued);
        result.AddRange(terminal);
        return result;
    }

    public bool TryEnqueueOrReuse(
        WorkspaceJobEntry entry,
        out AudioJobHandle? handle,
        out bool reusedExisting,
        out bool shouldSchedulePump)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_sync)
        {
            var existing = FindActiveDuplicateLocked(entry);
            if (existing is not null)
            {
                handle = existing;
                reusedExisting = true;
                shouldSchedulePump = false;
                return true;
            }

            var lane = GetLane(entry.Lane);
            if (lane.PendingCount >= _maxPendingPerLane)
            {
                handle = null;
                reusedExisting = false;
                shouldSchedulePump = false;
                return false;
            }

            lane.Queue.Enqueue(entry);
            lane.PendingCount++;
            _entries.Add(entry);
            Interlocked.Increment(ref _activeCount);
            handle = entry.ToHandle();
            reusedExisting = false;

            if (!lane.PumpScheduled)
            {
                lane.PumpScheduled = true;
                shouldSchedulePump = true;
            }
            else
            {
                shouldSchedulePump = false;
            }
        }

        RaiseChanged();
        return true;
    }

    public void ResetPumpScheduled(AudioJobKind laneKind)
    {
        lock (_sync)
        {
            var lane = GetLane(laneKind);
            lane.PumpScheduled = false;
            lane.Current = null;
        }
    }

    public bool TryDequeueNext(AudioJobKind laneKind, out WorkspaceJobEntry? entry)
    {
        lock (_sync)
        {
            var lane = GetLane(laneKind);
            while (lane.Queue.Count > 0)
            {
                var candidate = lane.Queue.Dequeue();
                if (candidate.IsTerminal)
                {
                    continue;
                }

                candidate.IsStarted = true;
                lane.Current = candidate;
                entry = candidate;
                return true;
            }

            lane.PumpScheduled = false;
            lane.Current = null;
            entry = null;
            return false;
        }
    }

    public void BeginCapacityWait(WorkspaceJobEntry entry)
    {
        lock (_sync)
        {
            entry.WaitingForRetry = true;
            entry.Status = AudioJobStatus.Queued;
            entry.IsWaitingForGlobalSlot = true;
            entry.StartedUtc = null;
        }

        RaiseChanged();
    }

    public void EndCapacityWait(WorkspaceJobEntry entry)
    {
        lock (_sync)
        {
            entry.WaitingForRetry = false;
        }
    }

    public void SetLaneSchedulerState(AudioJobKind laneKind, AudioJobState state)
    {
        var changed = false;
        lock (_sync)
        {
            var current = GetLane(laneKind).Current;
            // A direct operation can use this lane while the queued job backs off.
            if (current is null || current.IsTerminal || current.WaitingForRetry)
            {
                return;
            }

            if (state == AudioJobState.Queued)
            {
                if (current.Status != AudioJobStatus.Queued || !current.IsWaitingForGlobalSlot || current.StartedUtc is not null)
                {
                    current.Status = AudioJobStatus.Queued;
                    current.IsWaitingForGlobalSlot = true;
                    current.StartedUtc = null;
                    changed = true;
                }
            }
            else if (state == AudioJobState.Running)
            {
                if (current.Status != AudioJobStatus.Running || current.IsWaitingForGlobalSlot)
                {
                    current.Status = AudioJobStatus.Running;
                    current.IsWaitingForGlobalSlot = false;
                    current.StartedUtc ??= _timeProvider.GetUtcNow();
                    changed = true;
                }
            }
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    public void ReportProgress(WorkspaceJobEntry entry, AudioJobProgress progress)
    {
        var shouldNotify = false;
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (entry.IsTerminal || !entry.IsStarted)
            {
                return;
            }

            if (entry.Status != AudioJobStatus.Running)
            {
                entry.Status = AudioJobStatus.Running;
                entry.IsWaitingForGlobalSlot = false;
                entry.StartedUtc ??= now;
                shouldNotify = true;
            }

            var sanitizedPercent = entry.Percent;
            if (progress.Percent is { } pct && double.IsFinite(pct))
            {
                var clamped = Math.Clamp(pct, 0.0, 99.9);
                // Keep reported progress monotonic within a job (e.g., across multiple yt-dlp postprocessors or transient NA ticks).
                sanitizedPercent = sanitizedPercent is { } prev ? Math.Max(prev, clamped) : clamped;
            }

            TimeSpan? sanitizedEta = null;
            if (progress.Eta is { } eta && eta >= TimeSpan.Zero)
            {
                sanitizedEta = eta > MaxReportedEta ? MaxReportedEta : eta;
            }

            var stageChanged = !string.Equals(entry.Stage, progress.Stage, StringComparison.Ordinal);

            entry.Percent = sanitizedPercent;
            entry.Eta = sanitizedEta;
            entry.Stage = progress.Stage;

            var roundedPercent = sanitizedPercent.HasValue
                ? (int)Math.Round(sanitizedPercent.Value, MidpointRounding.AwayFromZero)
                : (int?)null;
            var roundedEtaSeconds = sanitizedEta.HasValue
                ? (int)Math.Ceiling(sanitizedEta.Value.TotalSeconds)
                : (int?)null;

            if (stageChanged)
            {
                shouldNotify = true;
            }
            else if (now - entry.LastNotifiedUtc >= ProgressThrottleInterval
                     && (roundedPercent != entry.LastNotifiedPercent
                         || roundedEtaSeconds != entry.LastNotifiedEtaSeconds))
            {
                shouldNotify = true;
            }

            if (shouldNotify)
            {
                entry.LastNotifiedUtc = now;
                entry.LastNotifiedPercent = roundedPercent;
                entry.LastNotifiedEtaSeconds = roundedEtaSeconds;
            }
        }

        if (shouldNotify)
        {
            RaiseChanged();
        }
    }

    public void CompleteEntry(
        WorkspaceJobEntry entry,
        AudioJobStatus finalStatus,
        AudioFile? resultFile = null,
        string? errorMessage = null)
    {
        AudioJobSnapshot? snapshot = null;
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (entry.IsTerminal)
            {
                return;
            }

            var lane = GetLane(entry.Lane);
            entry.Status = finalStatus;
            entry.IsWaitingForGlobalSlot = false;
            entry.FinishedUtc = now;
            entry.Eta = null;

            if (finalStatus == AudioJobStatus.Completed)
            {
                entry.Percent = 100.0;
                entry.Stage = null;
                if (entry.Operation == AudioJobOperation.YoutubeDownload
                    && !string.IsNullOrWhiteSpace(resultFile?.Title))
                {
                    entry.Title = resultFile.Title;
                }

                if (entry.Operation is AudioJobOperation.ApplyEffects or AudioJobOperation.Cut && resultFile is not null)
                {
                    entry.Summary = AudioJobSummaryFormatter.ForCompletedExport(resultFile) ?? entry.Summary;
                }

                entry.ResultTrackId = resultFile?.Id;
                entry.ResultFileName = resultFile?.FileName;
                entry.ResultDownloadUrl = resultFile?.AudioUrl;
                entry.ErrorMessage = null;
            }
            else if (finalStatus == AudioJobStatus.Failed)
            {
                entry.ErrorMessage = errorMessage;
            }

            if (ReferenceEquals(lane.Current, entry))
            {
                lane.Current = null;
            }

            lane.PendingCount = Math.Max(0, lane.PendingCount - 1);
            DecrementActiveCount();
            TrimHistoryLocked();
            snapshot = entry.ToSnapshot();
        }

        entry.InvokeGlobalReleaseOnce();
        entry.Completion.TrySetResult(snapshot);
        RaiseChanged();
    }

    public bool CancelJob(Guid jobId)
    {
        WorkspaceJobEntry? runningToCancel = null;
        WorkspaceJobEntry? queuedCancelled = null;
        AudioJobSnapshot? queuedSnapshot = null;
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            var entry = FindByIdLocked(jobId);
            if (entry is null || entry.IsTerminal)
            {
                return false;
            }

            entry.CancelRequested = true;
            if (!entry.IsStarted)
            {
                queuedSnapshot = CancelQueuedEntryLocked(entry, now);
                TrimHistoryLocked();
                queuedCancelled = entry;
            }
            else
            {
                runningToCancel = entry;
            }
        }

        if (queuedCancelled is not null)
        {
            FinalizeCancelledQueuedEntry(queuedCancelled, queuedSnapshot!);
            RaiseChanged();
            return true;
        }

        runningToCancel?.CancelCts();
        return true;
    }

    public int CancelAll()
    {
        List<(WorkspaceJobEntry Entry, AudioJobSnapshot Snapshot)> queuedCancelled = [];
        List<WorkspaceJobEntry> runningToCancel = [];
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            foreach (var entry in _entries)
            {
                if (entry.IsTerminal)
                {
                    continue;
                }

                entry.CancelRequested = true;
                if (!entry.IsStarted)
                {
                    queuedCancelled.Add((entry, CancelQueuedEntryLocked(entry, now)));
                }
                else
                {
                    runningToCancel.Add(entry);
                }
            }

            if (queuedCancelled.Count > 0)
            {
                TrimHistoryLocked();
            }
        }

        foreach (var (entry, snapshot) in queuedCancelled)
        {
            FinalizeCancelledQueuedEntry(entry, snapshot);
        }

        foreach (var entry in runningToCancel)
        {
            entry.CancelCts();
        }

        if (queuedCancelled.Count > 0)
        {
            RaiseChanged();
        }

        return queuedCancelled.Count + runningToCancel.Count;
    }

    private AudioJobSnapshot CancelQueuedEntryLocked(WorkspaceJobEntry entry, DateTimeOffset now)
    {
        var lane = GetLane(entry.Lane);
        entry.Status = AudioJobStatus.Cancelled;
        entry.IsWaitingForGlobalSlot = false;
        entry.Eta = null;
        entry.FinishedUtc = now;
        lane.PendingCount = Math.Max(0, lane.PendingCount - 1);
        DecrementActiveCount();
        return entry.ToSnapshot();
    }

    private static void FinalizeCancelledQueuedEntry(WorkspaceJobEntry entry, AudioJobSnapshot snapshot)
    {
        entry.InvokeGlobalReleaseOnce();
        entry.CancelAndDisposeCts();
        entry.Completion.TrySetResult(snapshot);
    }

    private AudioJobHandle? FindActiveDuplicateLocked(WorkspaceJobEntry candidate)
    {
        if (candidate.Operation == AudioJobOperation.YoutubeDownload && !string.IsNullOrWhiteSpace(candidate.SourceVideoId))
        {
            foreach (var entry in _entries)
            {
                if (!entry.IsTerminal
                    && entry.Operation == AudioJobOperation.YoutubeDownload
                    && string.Equals(entry.SourceVideoId, candidate.SourceVideoId, StringComparison.Ordinal))
                {
                    return entry.ToHandle();
                }
            }
        }
        else if (candidate.Operation == AudioJobOperation.ConvertToMp3 && candidate.SourceTrackId is { } trackId)
        {
            foreach (var entry in _entries)
            {
                if (!entry.IsTerminal
                    && entry.Operation == AudioJobOperation.ConvertToMp3
                    && entry.SourceTrackId == trackId)
                {
                    return entry.ToHandle();
                }
            }
        }

        return null;
    }

    public bool DismissJob(Guid jobId)
    {
        var removed = false;
        lock (_sync)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Id == jobId && _entries[i].IsTerminal)
                {
                    _entries.RemoveAt(i);
                    removed = true;
                    break;
                }
            }
        }

        if (removed)
        {
            RaiseChanged();
        }

        return removed;
    }

    public int ClearFinishedJobs()
    {
        var removed = 0;
        lock (_sync)
        {
            removed = _entries.RemoveAll(static e => e.IsTerminal);
        }

        if (removed > 0)
        {
            RaiseChanged();
        }

        return removed;
    }

    /// <summary>
    /// Rolls back a freshly enqueued entry when channel dispatch failed during shutdown.
    /// </summary>
    public void RollbackFailedDispatch(WorkspaceJobEntry entry)
    {
        lock (_sync)
        {
            if (_entries.Remove(entry))
            {
                var lane = GetLane(entry.Lane);
                entry.Status = AudioJobStatus.Cancelled;
                lane.PendingCount = Math.Max(0, lane.PendingCount - 1);
                lane.PumpScheduled = false;
                DecrementActiveCount();
            }
        }

        entry.InvokeGlobalReleaseOnce();
        entry.CancelAndDisposeCts();
        RaiseChanged();
    }

    private WorkspaceJobEntry? FindByIdLocked(Guid id)
    {
        foreach (var entry in _entries)
        {
            if (entry.Id == id)
            {
                return entry;
            }
        }

        return null;
    }

    private void TrimHistoryLocked()
    {
        var terminalCount = 0;
        foreach (var entry in _entries)
        {
            if (entry.IsTerminal)
            {
                terminalCount++;
            }
        }

        if (terminalCount <= _maxHistory)
        {
            return;
        }

        var toRemove = terminalCount - _maxHistory;
        for (var i = 0; i < _entries.Count && toRemove > 0;)
        {
            if (_entries[i].IsTerminal)
            {
                _entries.RemoveAt(i);
                toRemove--;
            }
            else
            {
                i++;
            }
        }
    }

    private void DecrementActiveCount()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeCount);
            if (current <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _activeCount, current - 1, current) == current)
            {
                return;
            }
        }
    }

    private LaneState GetLane(AudioJobKind kind) => kind switch
    {
        AudioJobKind.Processing => _processing,
        AudioJobKind.Download => _download,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only Processing and Download lanes are tracked.")
    };

    private void RaiseChanged() => _onChanged();

    private sealed class LaneState
    {
        public readonly Queue<WorkspaceJobEntry> Queue = new();
        public WorkspaceJobEntry? Current;
        public int PendingCount;
        public bool PumpScheduled;
    }
}

internal sealed class WorkspaceJobEntry
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Action _onGlobalRelease;
    private int _globalReleased;
    private int _ctsDisposed;

    public WorkspaceJobEntry(
        AudioJobKind lane,
        AudioJobOperation operation,
        string title,
        string? summary,
        string? sourceVideoId,
        int? sourceTrackId,
        DateTimeOffset createdUtc,
        Func<IProgress<AudioJobProgress>, CancellationToken, Task<AudioFile?>> execute,
        Action onGlobalRelease)
    {
        Id = Guid.NewGuid();
        Lane = lane;
        Operation = operation;
        Title = title;
        Summary = summary;
        SourceVideoId = sourceVideoId;
        SourceTrackId = sourceTrackId;
        CreatedUtc = createdUtc;
        Execute = execute;
        _onGlobalRelease = onGlobalRelease;
        Token = _cts.Token;
    }

    public Guid Id { get; }
    public AudioJobKind Lane { get; }
    public AudioJobOperation Operation { get; }
    public string Title { get; set; }
    public string? Summary { get; set; }
    public string? SourceVideoId { get; }
    public int? SourceTrackId { get; }
    public DateTimeOffset CreatedUtc { get; }
    public Func<IProgress<AudioJobProgress>, CancellationToken, Task<AudioFile?>> Execute { get; }
    public CancellationToken Token { get; }
    public TaskCompletionSource<AudioJobSnapshot> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AudioJobStatus Status { get; set; } = AudioJobStatus.Queued;
    public bool IsStarted { get; set; }
    public bool WaitingForRetry { get; set; }
    public bool CancelRequested { get; set; }
    public bool IsWaitingForGlobalSlot { get; set; }
    public double? Percent { get; set; }
    public TimeSpan? Eta { get; set; }
    public string? Stage { get; set; }
    public int? ResultTrackId { get; set; }
    public string? ResultFileName { get; set; }
    public string? ResultDownloadUrl { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? FinishedUtc { get; set; }

    public DateTimeOffset LastNotifiedUtc { get; set; } = DateTimeOffset.MinValue;
    public int? LastNotifiedPercent { get; set; }
    public int? LastNotifiedEtaSeconds { get; set; }

    public bool IsTerminal => Status is AudioJobStatus.Completed or AudioJobStatus.Failed or AudioJobStatus.Cancelled;

    public AudioJobSnapshot ToSnapshot() => new(
        Id,
        Lane,
        Operation,
        Title,
        Summary,
        Status,
        IsWaitingForGlobalSlot,
        Percent,
        Eta,
        Stage,
        SourceVideoId,
        SourceTrackId,
        ResultTrackId,
        ResultFileName,
        ResultDownloadUrl,
        ErrorMessage,
        CreatedUtc,
        StartedUtc,
        FinishedUtc);

    public AudioJobHandle ToHandle() => new(Id, ToSnapshot(), Completion.Task);

    public void InvokeGlobalReleaseOnce()
    {
        if (Interlocked.Exchange(ref _globalReleased, 1) == 0)
        {
            _onGlobalRelease();
        }
    }

    public void CancelCts()
    {
        if (Volatile.Read(ref _ctsDisposed) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void DisposeCts()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
        {
            _cts.Dispose();
        }
    }

    public void CancelAndDisposeCts()
    {
        CancelCts();
        DisposeCts();
    }
}
