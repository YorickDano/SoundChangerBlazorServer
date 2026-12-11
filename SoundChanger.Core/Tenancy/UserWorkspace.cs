using System.Diagnostics;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Core.Tenancy;

public sealed class UserWorkspace : IUserWorkspace
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _reservationLock = new();
    private readonly Lock _quotaLock = new();
    private readonly HashSet<string> _reservedPaths = new(PathComparer);
    private readonly AudioService _audioService;
    private readonly AudioJobScheduler? _jobScheduler;
    private long _lastAccessedUtcTicks;
    private long _cachedUsedBytes = -1;
    private long _reservedBytes;
    private int _activeCircuits;
    private int _processingJobState;
    private int _downloadJobState;

    public UserWorkspace(
        string workspaceKey,
        string rootPath,
        IYoutubeDownloader youtubeDownloader,
        TimeProvider? timeProvider = null,
        AudioLimitsOptions? limits = null,
        AudioJobScheduler? jobScheduler = null)
    {
        if (!Tenancy.WorkspaceKey.IsValid(workspaceKey))
        {
            throw new ArgumentException($"Invalid workspace key '{workspaceKey}'.", nameof(workspaceKey));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);

        WorkspaceKey = workspaceKey;
        RootPath = Path.GetFullPath(rootPath);
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastAccessedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        Limits = limits ?? new AudioLimitsOptions();
        QuotaBytes = Limits.GetQuotaBytes(IsGuest);
        _jobScheduler = jobScheduler;
        _audioService = new AudioService(RootPath, youtubeDownloader, this);
        _audioService.LibraryChanged += NotifyStorageChanged;
    }

    public string WorkspaceKey { get; }

    public string RootPath { get; }

    public IAudioService AudioService => _audioService;

    public bool IsGuest { get; }

    public DateTimeOffset LastAccessedUtc =>
        new(Interlocked.Read(ref _lastAccessedUtcTicks), TimeSpan.Zero);

    public int ActiveCircuits => Volatile.Read(ref _activeCircuits);

    public AudioLimitsOptions Limits { get; }

    public long QuotaBytes { get; }

    public long CachedUsedBytes
    {
        get
        {
            var cached = Interlocked.Read(ref _cachedUsedBytes);
            return cached >= 0 ? cached : GetUsedBytes();
        }
    }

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

    public event Action? StorageChanged;

    public void Touch() =>
        Interlocked.Exchange(ref _lastAccessedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);

    public void EnterCircuit()
    {
        Interlocked.Increment(ref _activeCircuits);
        Touch();
    }

    public void ExitCircuit()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeCircuits);
            if (current <= 0)
            {
                break;
            }

            if (Interlocked.CompareExchange(ref _activeCircuits, current - 1, current) == current)
            {
                break;
            }
        }

        Touch();
    }

    public string ReserveUniqueFileName(
        string baseName,
        Func<string, bool>? isPathInUse,
        params string[] extensions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        if (extensions.Length == 0)
        {
            throw new ArgumentException("At least one extension is required.", nameof(extensions));
        }

        lock (_reservationLock)
        {
            var candidate = baseName;
            var suffix = 1;

            while (extensions.Any(extension =>
                   {
                       var path = Path.Combine(RootPath, candidate + extension);
                       return File.Exists(path)
                              || _reservedPaths.Contains(path)
                              || (isPathInUse?.Invoke(path) ?? false);
                   }))
            {
                candidate = $"{baseName}_{++suffix}";
            }

            foreach (var extension in extensions)
            {
                _reservedPaths.Add(Path.Combine(RootPath, candidate + extension));
            }

            return candidate;
        }
    }

    public void ReleaseReservedPaths(params string[] paths)
    {
        lock (_reservationLock)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrEmpty(path))
                {
                    _reservedPaths.Remove(path);
                }
            }
        }
    }

    public long GetUsedBytes()
    {
        if (!Directory.Exists(RootPath))
        {
            Interlocked.Exchange(ref _cachedUsedBytes, 0);
            return 0;
        }

        long total = 0;

        try
        {
            foreach (var file in new DirectoryInfo(RootPath).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    total += file.Length;
                }
                catch (FileNotFoundException)
                {
                    // Deleted between enumeration and stat.
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        Interlocked.Exchange(ref _cachedUsedBytes, total);
        return total;
    }

    public long EnsureCapacity(long additionalBytes)
    {
        lock (_quotaLock)
        {
            return EnsureCapacityLocked(additionalBytes);
        }
    }

    public WorkspaceCapacityReservation ReserveCapacity(long bytes)
    {
        var reserve = Math.Max(0, bytes);
        long remainingBefore;

        lock (_quotaLock)
        {
            remainingBefore = EnsureCapacityLocked(reserve);
            _reservedBytes += reserve;
        }

        return new WorkspaceCapacityReservation(remainingBefore, () =>
        {
            lock (_quotaLock)
            {
                _reservedBytes = Math.Max(0, _reservedBytes - reserve);
            }

            Interlocked.Exchange(ref _cachedUsedBytes, -1);
        });
    }

    private long EnsureCapacityLocked(long additionalBytes)
    {
        var used = GetUsedBytes();
        var committed = used + _reservedBytes;
        if (committed + Math.Max(0, additionalBytes) > QuotaBytes)
        {
            throw AudioLimitExceededException.Quota(committed, QuotaBytes);
        }

        return Math.Max(0, QuotaBytes - committed);
    }

    public void NotifyStorageChanged()
    {
        Interlocked.Exchange(ref _cachedUsedBytes, -1);
        RaiseEventSafely(StorageChanged, nameof(StorageChanged));
    }

    public async Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        Touch();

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

                RaiseEventSafely(JobStateChanged, nameof(JobStateChanged));
                try
                {
                    return await job(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    SetJobState(kind, AudioJobState.Idle);
                }
            }

            return await _jobScheduler
                .RunAsync(WorkspaceKey, kind, job, state => SetJobState(kind, state), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Touch();
        }
    }

    public void Dispose()
    {
        _audioService.LibraryChanged -= NotifyStorageChanged;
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
            RaiseEventSafely(JobStateChanged, nameof(JobStateChanged));
        }
    }

    private static void RaiseEventSafely(Action? handler, string eventName)
    {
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
            Debug.WriteLine($"UserWorkspace.{eventName} subscriber threw: {ex.Message}");
        }
    }
}
