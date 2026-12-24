using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Jobs;

public enum AudioJobKind
{
    /// <summary>CPU-heavy work: effects export, cuts, FFmpeg conversions.</summary>
    Processing,

    /// <summary>YouTube downloads (network plus yt-dlp/FFmpeg post-processing).</summary>
    Download,

    /// <summary>Waveform peak extraction for the Cutter; always unscoped.</summary>
    Peaks
}

public enum AudioJobState
{
    Idle,
    Queued,
    Running
}

/// <summary>
/// Process-wide gate for expensive audio work. Each lane runs a bounded number
/// of jobs at once and keeps a bounded wait queue; each workspace may have at
/// most one job queued or running per lane (up to one Download plus one
/// Processing concurrently), so one user cannot occupy every slot. A separate
/// unscoped Peaks lane keeps Cutter waveform extraction off the Processing lane.
/// </summary>
public sealed class AudioJobScheduler : IDisposable
{
    private readonly Lane _processing;
    private readonly Lane _download;
    private readonly Lane _peaks;
    private readonly Lock _slotLock = new();
    private readonly HashSet<WorkspaceJobSlot> _busySlots = [];
    private readonly Dictionary<(string Client, AudioJobKind Kind), int> _clientJobs = [];
    private readonly int _maxClientJobs;

    public AudioJobScheduler(AudioLimitsOptions? limits = null)
    {
        limits ??= new AudioLimitsOptions();
        _maxClientJobs = limits.MaxLaneJobsPerGuestIp;
        var maxQueued = Math.Max(0, limits.MaxQueuedJobs);
        _processing = new Lane(limits.EffectiveMaxConcurrentProcessingJobs, maxQueued);
        _download = new Lane(Math.Max(1, limits.MaxConcurrentDownloads), maxQueued);
        _peaks = new Lane(limits.EffectiveMaxConcurrentPeakJobs, Math.Max(0, limits.MaxQueuedPeakJobs));
    }

    internal int GetActiveAndQueuedCount(AudioJobKind kind)
    {
        var lane = GetLane(kind);
        return Volatile.Read(ref lane.ActiveAndQueued);
    }

    public int GetQueuedCount(AudioJobKind kind)
    {
        var lane = GetLane(kind);
        return Math.Max(0, Volatile.Read(ref lane.ActiveAndQueued) - lane.MaxConcurrent);
    }

    public async Task<T> RunAsync<T>(
        string workspaceKey,
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        Action<AudioJobState>? onStateChanged = null,
        CancellationToken cancellationToken = default,
        string? clientKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);
        ArgumentNullException.ThrowIfNull(job);
        if (kind == AudioJobKind.Peaks)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Peaks jobs are always unscoped; use RunUnscopedAsync.");
        }

        var slot = new WorkspaceJobSlot(workspaceKey, kind);
        lock (_slotLock)
        {
            if (_busySlots.Contains(slot))
            {
                throw UserFacingException.WorkspaceBusy();
            }

            if (clientKey is not null)
            {
                var count = _clientJobs.GetValueOrDefault((clientKey, kind));
                if (count >= _maxClientJobs)
                {
                    throw UserFacingException.TooManyJobsFromNetwork();
                }
                _clientJobs[(clientKey, kind)] = count + 1;
            }
            _busySlots.Add(slot);
        }

        try
        {
            return await RunOnLaneAsync(kind, job, onStateChanged, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Release both slots after the Idle notification to avoid overwriting the next job's state.
            lock (_slotLock)
            {
                _busySlots.Remove(slot);
                if (clientKey is not null && --_clientJobs[(clientKey, kind)] == 0)
                {
                    _clientJobs.Remove((clientKey, kind));
                }
            }
        }
    }

    /// <summary>
    /// Runs a shared/process-wide job (such as a cached playlist metadata fetch) on
    /// <paramref name="kind"/>'s concurrency lane without occupying a single workspace's slot.
    /// </summary>
    public Task<T> RunUnscopedAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        return RunOnLaneAsync(kind, job, onStateChanged: null, cancellationToken);
    }

    private async Task<T> RunOnLaneAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        Action<AudioJobState>? onStateChanged,
        CancellationToken cancellationToken)
    {
        var lane = GetLane(kind);
        var capacityReserved = false;
        var stateReported = false;

        try
        {
            if (!TryReserveCapacity(lane))
            {
                throw UserFacingException.ServerBusy();
            }

            capacityReserved = true;

            var wait = lane.Slots.WaitAsync(cancellationToken);
            if (!wait.IsCompleted)
            {
                stateReported = true;
                NotifyStateChanged(onStateChanged, AudioJobState.Queued);
            }

            await wait.ConfigureAwait(false);

            try
            {
                stateReported = true;
                NotifyStateChanged(onStateChanged, AudioJobState.Running);
                return await job(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    lane.Slots.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Scheduler was disposed while an in-flight job was unwinding.
                }
            }
        }
        finally
        {
            if (capacityReserved)
            {
                Interlocked.Decrement(ref lane.ActiveAndQueued);
            }

            if (stateReported)
            {
                NotifyStateChanged(onStateChanged, AudioJobState.Idle);
            }
        }
    }

    public void Dispose()
    {
        _processing.Slots.Dispose();
        _download.Slots.Dispose();
        _peaks.Slots.Dispose();
    }

    private Lane GetLane(AudioJobKind kind) => kind switch
    {
        AudioJobKind.Processing => _processing,
        AudioJobKind.Download => _download,
        AudioJobKind.Peaks => _peaks,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    private static bool TryReserveCapacity(Lane lane)
    {
        while (true)
        {
            var current = Volatile.Read(ref lane.ActiveAndQueued);
            if (current >= lane.Capacity)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref lane.ActiveAndQueued, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private static void NotifyStateChanged(Action<AudioJobState>? onStateChanged, AudioJobState state) =>
        SafeEvents.Raise(onStateChanged, state, $"AudioJobScheduler.StateChanged({state})");

    private readonly record struct WorkspaceJobSlot(string WorkspaceKey, AudioJobKind Kind);

    private sealed class Lane(int maxConcurrent, int maxQueued)
    {
        public readonly SemaphoreSlim Slots = new(maxConcurrent, maxConcurrent);
        public readonly int MaxConcurrent = maxConcurrent;
        public readonly int Capacity = (int)Math.Min(int.MaxValue, (long)maxConcurrent + maxQueued);
        public int ActiveAndQueued;
    }
}
