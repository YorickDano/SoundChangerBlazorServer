using System.Collections.Concurrent;
using System.Diagnostics;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Jobs;

public enum AudioJobKind
{
    /// <summary>CPU-heavy work: effects export, cuts, FFmpeg conversions.</summary>
    Processing,

    /// <summary>YouTube downloads (network plus yt-dlp/FFmpeg post-processing).</summary>
    Download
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
/// Processing concurrently), so one user cannot occupy every slot.
/// </summary>
public sealed class AudioJobScheduler : IDisposable
{
    private readonly Lane _processing;
    private readonly Lane _download;
    private readonly ConcurrentDictionary<WorkspaceJobSlot, byte> _busySlots = new(WorkspaceJobSlotComparer.Instance);

    public AudioJobScheduler(AudioLimitsOptions? limits = null)
    {
        limits ??= new AudioLimitsOptions();
        _processing = new Lane(limits.EffectiveMaxConcurrentProcessingJobs, limits.EffectiveMaxQueuedJobs);
        _download = new Lane(limits.EffectiveMaxConcurrentDownloads, limits.EffectiveMaxQueuedJobs);
    }

    public int GetPendingCount(AudioJobKind kind)
    {
        var lane = GetLane(kind);
        return Volatile.Read(ref lane.Pending);
    }

    public int GetQueuedCount(AudioJobKind kind)
    {
        var lane = GetLane(kind);
        return Math.Max(0, Volatile.Read(ref lane.Pending) - lane.MaxConcurrent);
    }

    public async Task<T> RunAsync<T>(
        string workspaceKey,
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        Action<AudioJobState>? onStateChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);
        ArgumentNullException.ThrowIfNull(job);

        var slot = new WorkspaceJobSlot(workspaceKey, kind);
        if (!_busySlots.TryAdd(slot, 0))
        {
            throw new AudioJobRejectedException(AudioJobRejectedException.WorkspaceBusyMessage);
        }

        var lane = GetLane(kind);
        var pendingReserved = false;
        var stateReported = false;

        try
        {
            if (!TryReservePending(lane))
            {
                throw new AudioJobRejectedException(AudioJobRejectedException.ServerBusyMessage);
            }

            pendingReserved = true;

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
                lane.Slots.Release();
            }
        }
        finally
        {
            if (pendingReserved)
            {
                Interlocked.Decrement(ref lane.Pending);
            }

            _busySlots.TryRemove(slot, out _);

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
    }

    private Lane GetLane(AudioJobKind kind) => kind == AudioJobKind.Download ? _download : _processing;

    private static bool TryReservePending(Lane lane)
    {
        while (true)
        {
            var current = Volatile.Read(ref lane.Pending);
            if (current >= lane.Capacity)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref lane.Pending, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private static void NotifyStateChanged(Action<AudioJobState>? onStateChanged, AudioJobState state)
    {
        if (onStateChanged is null)
        {
            return;
        }

        try
        {
            onStateChanged(state);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"AudioJobScheduler state callback failed for {state}: {ex.Message}");
        }
    }

    private readonly record struct WorkspaceJobSlot(string WorkspaceKey, AudioJobKind Kind);

    private sealed class WorkspaceJobSlotComparer : IEqualityComparer<WorkspaceJobSlot>
    {
        public static readonly WorkspaceJobSlotComparer Instance = new();

        public bool Equals(WorkspaceJobSlot x, WorkspaceJobSlot y) =>
            x.Kind == y.Kind && string.Equals(x.WorkspaceKey, y.WorkspaceKey, StringComparison.Ordinal);

        public int GetHashCode(WorkspaceJobSlot obj) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(obj.WorkspaceKey), obj.Kind);
    }

    private sealed class Lane(int maxConcurrent, int maxQueued)
    {
        public readonly SemaphoreSlim Slots = new(maxConcurrent, maxConcurrent);
        public readonly int MaxConcurrent = maxConcurrent;
        public readonly int Capacity = maxConcurrent + maxQueued;
        public int Pending;
    }
}
