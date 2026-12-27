using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;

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
public sealed class AudioJobScheduler
{
    private readonly Lane _processing;
    private readonly Lane _download;
    private readonly Lane _peaks;
    private readonly ILogger<AudioJobScheduler> _logger;
    private readonly Lock _slotLock = new();
    private readonly HashSet<WorkspaceJobSlot> _busySlots = [];
    private readonly Dictionary<(string Client, AudioJobKind Kind), int> _clientJobs = [];
    private readonly int _maxClientJobs;

    public AudioJobScheduler(AudioLimitsOptions limits, ILogger<AudioJobScheduler> logger)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _maxClientJobs = limits.MaxLaneJobsPerGuestIp;
        var maxQueued = Math.Max(0, limits.MaxQueuedJobs);
        _processing = new Lane(limits.EffectiveMaxConcurrentProcessingJobs, maxQueued);
        _download = new Lane(Math.Max(1, limits.MaxConcurrentDownloads), maxQueued);
        _peaks = new Lane(limits.EffectiveMaxConcurrentPeakJobs, Math.Max(0, limits.MaxQueuedPeakJobs));
    }

    public int GetQueuedCount(AudioJobKind kind) =>
        (int)(GetLane(kind).Limiter.GetStatistics()?.CurrentQueuedCount ?? 0);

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
        var stateReported = false;

        try
        {
            var acquire = lane.Limiter.AcquireAsync(1, cancellationToken);
            if (!acquire.IsCompleted)
            {
                stateReported = true;
                NotifyStateChanged(onStateChanged, AudioJobState.Queued);
            }

            using var lease = await acquire.ConfigureAwait(false);
            if (!lease.IsAcquired)
            {
                throw UserFacingException.ServerBusy();
            }

            stateReported = true;
            NotifyStateChanged(onStateChanged, AudioJobState.Running);
            return await job(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (stateReported)
            {
                NotifyStateChanged(onStateChanged, AudioJobState.Idle);
            }
        }
    }

    private Lane GetLane(AudioJobKind kind) => kind switch
    {
        AudioJobKind.Processing => _processing,
        AudioJobKind.Download => _download,
        AudioJobKind.Peaks => _peaks,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    private void NotifyStateChanged(Action<AudioJobState>? onStateChanged, AudioJobState state)
    {
        if (onStateChanged is null)
        {
            return;
        }

        foreach (var handler in onStateChanged.GetInvocationList())
        {
            try
            {
                ((Action<AudioJobState>)handler)(state);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "AudioJobScheduler.StateChanged({State}) subscriber threw: {ExceptionType}",
                    state,
                    ex.GetType().Name);
            }
        }
    }

    private readonly record struct WorkspaceJobSlot(string WorkspaceKey, AudioJobKind Kind);

    private sealed class Lane(int permits, int queue)
    {
        public ConcurrencyLimiter Limiter { get; } = new(new ConcurrencyLimiterOptions
        {
            PermitLimit = Math.Max(1, permits),
            QueueLimit = Math.Max(0, queue),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }
}
