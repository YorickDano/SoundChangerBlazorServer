using System.Diagnostics;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Manages disk storage, path reservations, disk quotas, and unused-file cleanup
/// for a single workspace directory.
/// </summary>
public sealed class WorkspaceStorage
{
    private static readonly StringComparer PathComparer = FileSystemPathComparison.Comparer;

    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
    private readonly Func<IReadOnlyCollection<string>> _getReferencedPaths;
    private readonly Action<long>? _ensureGlobalCapacity;
    private readonly Lock _reservationLock = new();
    private readonly Lock _quotaLock = new();
    private readonly Dictionary<string, int> _reservedPaths = new(PathComparer);
    private long _cachedUsedBytes = -1;
    private long _reservedBytes;

    public WorkspaceStorage(
        string rootPath,
        long quotaBytes,
        AudioLimitsOptions limits,
        TimeProvider timeProvider,
        Func<IReadOnlyCollection<string>> getReferencedPaths,
        Action<long>? ensureGlobalCapacity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(getReferencedPaths);

        RootPath = Path.GetFullPath(rootPath);
        QuotaBytes = quotaBytes;
        _limits = limits;
        _timeProvider = timeProvider;
        _getReferencedPaths = getReferencedPaths;
        _ensureGlobalCapacity = ensureGlobalCapacity;
    }

    public string RootPath { get; }

    public long QuotaBytes { get; }

    public long CachedUsedBytes
    {
        get
        {
            var cached = Interlocked.Read(ref _cachedUsedBytes);
            return cached >= 0 ? cached : GetUsedBytes();
        }
    }

    public event Action? StorageChanged;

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

    public long GetUsedBytes()
    {
        var total = StorageFileHelper.GetDirectorySizeBytes(RootPath);
        Interlocked.Exchange(ref _cachedUsedBytes, total);
        return total;
    }

    public FileCleanupResult DeleteUnusedFiles(TimeSpan minAge, long? bytesToFree = null)
    {
        var result = DeleteUnusedFilesCore(minAge, bytesToFree);
        if (result.FilesRemoved > 0)
        {
            NotifyStorageChanged();
        }

        return result;
    }

    public long EnsureSpaceAvailable(long requiredBytes)
    {
        var incoming = Math.Max(0, requiredBytes);
        long remaining;
        bool deleted;

        lock (_quotaLock)
        {
            remaining = EnsureLocalSpaceLocked(incoming, out deleted);
        }

        if (deleted)
        {
            NotifyStorageChanged();
        }

        // Check global capacity strictly outside _quotaLock so cross-workspace cleanup
        // can never invert lock ordering with another workspace's _quotaLock.
        if (incoming > 0)
        {
            _ensureGlobalCapacity?.Invoke(incoming);
        }

        return remaining;
    }

    public void VerifyWithinQuota() => EnsureSpaceAvailable(0);

    public SpaceReservation ReserveSpace(long bytes)
    {
        var reserve = Math.Max(0, bytes);

        // Enforce global cap outside _quotaLock to keep lock ordering strictly one-way.
        if (reserve > 0)
        {
            _ensureGlobalCapacity?.Invoke(reserve);
        }

        long remainingBefore;
        bool deleted;

        lock (_quotaLock)
        {
            remainingBefore = EnsureLocalSpaceLocked(reserve, out deleted);
            _reservedBytes += reserve;
        }

        if (deleted)
        {
            NotifyStorageChanged();
        }

        return new SpaceReservation(remainingBefore, () =>
        {
            lock (_quotaLock)
            {
                _reservedBytes = Math.Max(0, _reservedBytes - reserve);
            }

            Interlocked.Exchange(ref _cachedUsedBytes, -1);
        });
    }

    public void NotifyStorageChanged()
    {
        Interlocked.Exchange(ref _cachedUsedBytes, -1);
        RaiseStorageChangedSafely();
    }

    private void AddNormalizedReservationLocked(string fullPath)
    {
        _reservedPaths[fullPath] = _reservedPaths.TryGetValue(fullPath, out var count) ? count + 1 : 1;
    }

    private long EnsureLocalSpaceLocked(long incoming, out bool deleted)
    {
        deleted = false;
        var used = GetUsedBytes();
        var committed = used + _reservedBytes;

        if (committed + incoming > QuotaBytes)
        {
            var overflow = committed + incoming - QuotaBytes;
            var cleaned = DeleteUnusedFilesCore(minAge: TimeSpan.Zero, bytesToFree: overflow);
            if (cleaned.FilesRemoved > 0)
            {
                deleted = true;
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

    private FileCleanupResult DeleteUnusedFilesCore(TimeSpan minAge, long? bytesToFree = null)
    {
        if (!Directory.Exists(RootPath))
        {
            return default;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoffUtc = StorageFileHelper.GetAgeCutoffUtc(nowUtc, minAge);
        var partCutoffUtc = nowUtc - _limits.DownloadTimeout;

        var referenced = _getReferencedPaths();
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

            // Cut files live on disk outside AudioService and are discovered by name on /cutter.
            // Protect generated cuts during opportunistic quota cleanup (minAge == 0), while allowing TTL cleanup.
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

            if (StorageFileHelper.TryDeleteFile(file, out var length))
            {
                removed++;
                freed += length;
            }
        }

        return new FileCleanupResult(removed, freed);
    }

    private void RaiseStorageChangedSafely()
    {
        var handler = StorageChanged;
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
            Debug.WriteLine($"WorkspaceStorage.StorageChanged subscriber threw: {ex.Message}");
        }
    }
}
