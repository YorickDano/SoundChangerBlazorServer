using System.Diagnostics;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

public sealed class UserWorkspace : IUserWorkspace
{
    private static readonly StringComparer PathComparer = FileSystemPathComparison.Comparer;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _reservationLock = new();
    private readonly Lock _quotaLock = new();
    private readonly Dictionary<string, int> _reservedPaths = new(PathComparer);
    private readonly AudioService _audioService;
    private readonly AudioJobScheduler? _jobScheduler;
    private readonly Action<long>? _ensureGlobalCapacity;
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
        RootPath = Path.GetFullPath(rootPath);
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastAccessedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        Limits = limits ?? new AudioLimitsOptions();
        QuotaBytes = Limits.GetQuotaBytes(IsGuest);
        _jobScheduler = jobScheduler;
        _ensureGlobalCapacity = ensureGlobalCapacity;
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
                       var path = Path.GetFullPath(Path.Combine(RootPath, candidate + extension));
                       return File.Exists(path)
                              || _reservedPaths.ContainsKey(path)
                              || (isPathInUse?.Invoke(path) ?? false);
                   }))
            {
                candidate = $"{baseName}_{++suffix}";
            }

            var fullPaths = new List<string>(extensions.Length);
            foreach (var extension in extensions)
            {
                fullPaths.Add(Path.GetFullPath(Path.Combine(RootPath, candidate + extension)));
            }

            foreach (var fullPath in fullPaths)
            {
                AddNormalizedReservationLocked(fullPath);
            }

            return candidate;
        }
    }

    public void ReservePaths(params string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }

        // Normalize all paths before mutating the ref-counted map so an invalid path
        // cannot leave earlier entries partially reserved.
        var normalized = new List<string>(paths.Length);
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                normalized.Add(Path.GetFullPath(path));
            }
        }

        if (normalized.Count == 0)
        {
            return;
        }

        lock (_reservationLock)
        {
            foreach (var fullPath in normalized)
            {
                AddNormalizedReservationLocked(fullPath);
            }
        }
    }

    public void ReleaseReservedPaths(params string[] paths)
    {
        lock (_reservationLock)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(path);
                if (_reservedPaths.TryGetValue(fullPath, out var count))
                {
                    if (count <= 1)
                    {
                        _reservedPaths.Remove(fullPath);
                    }
                    else
                    {
                        _reservedPaths[fullPath] = count - 1;
                    }
                }
            }
        }
    }

    public IReadOnlyCollection<string> GetReservedPaths()
    {
        lock (_reservationLock)
        {
            return _reservedPaths.Keys.ToHashSet(PathComparer);
        }
    }

    private void AddNormalizedReservationLocked(string fullPath)
    {
        _reservedPaths[fullPath] = _reservedPaths.TryGetValue(fullPath, out var count) ? count + 1 : 1;
    }

    public WorkspaceSweepResult EvictUnreferencedFiles(TimeSpan minAge, long? bytesToFree = null)
    {
        var result = EvictUnreferencedFilesCore(minAge, bytesToFree);
        if (result.FilesRemoved > 0)
        {
            NotifyStorageChanged();
        }

        return result;
    }

    private WorkspaceSweepResult EvictUnreferencedFilesCore(TimeSpan minAge, long? bytesToFree = null)
    {
        if (!Directory.Exists(RootPath))
        {
            return default;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoffUtc = DirectoryStorageUtils.ComputeCutoffUtc(nowUtc, minAge);
        var partCutoffUtc = nowUtc - Limits.DownloadTimeout;

        var referenced = _audioService.GetReferencedPaths();
        var reserved = GetReservedPaths();

        List<FileInfo> candidates;
        try
        {
            candidates = new DirectoryInfo(RootPath)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .OrderBy(static f => f.LastWriteTimeUtc)
                .ToList();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            return default;
        }

        var removed = 0;
        long freed = 0;

        foreach (var file in candidates)
        {
            if (bytesToFree is > 0 && freed >= bytesToFree.Value)
            {
                break;
            }

            var fullPath = Path.GetFullPath(file.FullName);

            if (referenced.Contains(fullPath) || reserved.Contains(fullPath))
            {
                continue;
            }

            // Until Plan 06 adds a per-workspace CutRegistry, cut files live on disk
            // outside AudioService and are discovered by name on /cutter. Protect generated
            // cuts during opportunistic quota eviction (minAge == 0), while allowing TTL sweeps.
            if (minAge <= TimeSpan.Zero && AudioFileName.IsGeneratedCutFileName(file.Name))
            {
                continue;
            }

            var ext = file.Extension;
            if ((ext.Equals(".part", StringComparison.OrdinalIgnoreCase)
                 || ext.Equals(".ytdl", StringComparison.OrdinalIgnoreCase))
                && file.LastWriteTimeUtc > partCutoffUtc)
            {
                continue;
            }

            if (file.LastWriteTimeUtc > cutoffUtc)
            {
                continue;
            }

            if (DirectoryStorageUtils.TryDeleteFileWithSize(file, out var length))
            {
                removed++;
                freed += length;
            }
        }

        return new WorkspaceSweepResult(removed, freed);
    }

    public long GetUsedBytes()
    {
        var total = DirectoryStorageUtils.GetDirectorySizeBytes(RootPath);
        Interlocked.Exchange(ref _cachedUsedBytes, total);
        return total;
    }

    public long EnsureCapacity(long additionalBytes)
    {
        var incoming = Math.Max(0, additionalBytes);
        long remaining;
        bool evicted;

        lock (_quotaLock)
        {
            remaining = EnsureLocalCapacityLocked(incoming, out evicted);
        }

        if (evicted)
        {
            NotifyStorageChanged();
        }

        // Check global capacity strictly outside _quotaLock so cross-workspace eviction
        // can never invert lock ordering with another workspace's _quotaLock.
        if (incoming > 0)
        {
            _ensureGlobalCapacity?.Invoke(incoming);
        }

        return remaining;
    }

    public WorkspaceCapacityReservation ReserveCapacity(long bytes)
    {
        var reserve = Math.Max(0, bytes);

        // Enforce global cap outside _quotaLock to keep lock ordering strictly one-way.
        if (reserve > 0)
        {
            _ensureGlobalCapacity?.Invoke(reserve);
        }

        long remainingBefore;
        bool evicted;

        lock (_quotaLock)
        {
            remainingBefore = EnsureLocalCapacityLocked(reserve, out evicted);
            _reservedBytes += reserve;
        }

        if (evicted)
        {
            NotifyStorageChanged();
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

    private long EnsureLocalCapacityLocked(long incoming, out bool evicted)
    {
        evicted = false;
        var used = GetUsedBytes();
        var committed = used + _reservedBytes;

        if (committed + incoming > QuotaBytes)
        {
            // Evict oldest unreferenced files first, stopping once enough capacity is freed.
            var overflow = committed + incoming - QuotaBytes;
            var swept = EvictUnreferencedFilesCore(minAge: TimeSpan.Zero, bytesToFree: overflow);
            if (swept.FilesRemoved > 0)
            {
                evicted = true;
                used = GetUsedBytes();
                committed = used + _reservedBytes;
            }
        }

        if (committed + incoming > QuotaBytes)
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

                RaiseEventSafely(JobStateChanged, nameof(JobStateChanged));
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
