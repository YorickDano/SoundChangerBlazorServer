using System.Collections.Concurrent;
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
/// most one job queued or running, so one user cannot occupy every slot.
/// </summary>
public sealed class AudioJobScheduler : IDisposable
{
    private readonly Lane _processing;
    private readonly Lane _download;
    private readonly ConcurrentDictionary<string, byte> _busyWorkspaces = new(StringComparer.Ordinal);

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

    public async Task<T> RunAsync<T>(
        string workspaceKey,
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        Action<AudioJobState>? onStateChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);
        ArgumentNullException.ThrowIfNull(job);

        if (!_busyWorkspaces.TryAdd(workspaceKey, 0))
        {
            throw new AudioJobRejectedException(AudioJobRejectedException.WorkspaceBusyMessage);
        }

        var lane = GetLane(kind);
        var stateReported = false;

        try
        {
            if (Interlocked.Increment(ref lane.Pending) > lane.Capacity)
            {
                throw new AudioJobRejectedException(AudioJobRejectedException.ServerBusyMessage);
            }

            var wait = lane.Slots.WaitAsync(cancellationToken);
            if (!wait.IsCompleted)
            {
                stateReported = true;
                onStateChanged?.Invoke(AudioJobState.Queued);
            }

            await wait.ConfigureAwait(false);

            try
            {
                stateReported = true;
                onStateChanged?.Invoke(AudioJobState.Running);
                return await job(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lane.Slots.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref lane.Pending);
            _busyWorkspaces.TryRemove(workspaceKey, out _);

            if (stateReported)
            {
                onStateChanged?.Invoke(AudioJobState.Idle);
            }
        }
    }

    public void Dispose()
    {
        _processing.Slots.Dispose();
        _download.Slots.Dispose();
    }

    private Lane GetLane(AudioJobKind kind) => kind == AudioJobKind.Download ? _download : _processing;

    private sealed class Lane(int maxConcurrent, int maxQueued)
    {
        public readonly SemaphoreSlim Slots = new(maxConcurrent, maxConcurrent);
        public readonly int Capacity = maxConcurrent + maxQueued;
        public int Pending;
    }
}
