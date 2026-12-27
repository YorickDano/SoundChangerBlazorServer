using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Manages disk storage, unified <see cref="WriteReservation"/> tracking (bytes + paths),
/// disk quotas, and unused-file cleanup for a single workspace directory.
/// </summary>
internal sealed class WorkspaceStorage
{
    internal const string StagingFolderName = ".dl";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
    private readonly Func<IReadOnlySet<string>> _getReferencedPaths;
    private readonly Action _onChanged;
    private readonly Action<long, bool>? _ensureGlobalCapacity;
    private readonly Func<string, long?> _getAvailableFreeSpace;
    private readonly Lock _reservationLock = new();
    private readonly Lock _quotaLock = new();
    private readonly Dictionary<string, int> _reservedPaths = new(PathComparer);
    private long _cachedUsedBytes = -1;
    private long _reservedBytes;
    private long _incomingTransfers;

    public WorkspaceStorage(
        string rootPath,
        long quotaBytes,
        AudioLimitsOptions limits,
        TimeProvider timeProvider,
        Func<IReadOnlySet<string>> getReferencedPaths,
        Action? onChanged = null,
        Action<long, bool>? ensureGlobalCapacity = null,
        Func<string, long?>? getAvailableFreeSpace = null)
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
        _onChanged = onChanged ?? (static () => { });
        _ensureGlobalCapacity = ensureGlobalCapacity;
        _getAvailableFreeSpace = getAvailableFreeSpace ?? TryGetDriveAvailableFreeSpace;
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

    public long ReservedBytes => Interlocked.Read(ref _reservedBytes);

    public long IncomingTransfers => Interlocked.Read(ref _incomingTransfers);

    // A transfer changes which group owns the bytes. The source is already counted globally.
    public WriteReservation ReserveTransfer(long bytes)
    {
        lock (_quotaLock)
        {
            var remaining = QuotaBytes - GetUsedBytes() - _reservedBytes - _incomingTransfers;
            if (bytes > remaining)
            {
                throw UserFacingException.Quota(QuotaBytes - remaining, QuotaBytes);
            }
            Interlocked.Add(ref _incomingTransfers, bytes);
            return new WriteReservation(remaining, () =>
            {
                Interlocked.Exchange(ref _cachedUsedBytes, -1);
                Interlocked.Add(ref _incomingTransfers, -bytes);
            }, releasePaths: null);
        }
    }

    public long CachedCommittedBytes => CachedUsedBytes + ReservedBytes;

    public bool HasReservedPaths
    {
        get
        {
            lock (_reservationLock)
            {
                return _reservedPaths.Count > 0;
            }
        }
    }

    public (string BaseName, WriteReservation Reservation) ReserveUniqueFileName(
        string baseName,
        params string[] extensions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        if (extensions.Length == 0)
        {
            throw new ArgumentException("At least one extension is required.", nameof(extensions));
        }

        // Snapshot referenced library paths BEFORE acquiring _reservationLock so we never
        // invert lock ordering with AudioLibrary._sync -> WorkspaceStorage._reservationLock.
        var referenced = _getReferencedPaths();
        string candidate;
        string[] fullPaths;

        lock (_reservationLock)
        {
            candidate = baseName;
            var suffix = 1;

            while (extensions.Any(extension =>
                   {
                       var path = Path.GetFullPath(Path.Combine(RootPath, candidate + extension));
                       return File.Exists(path)
                              || _reservedPaths.ContainsKey(path)
                              || referenced.Contains(path);
                   }))
            {
                candidate = $"{baseName}_{++suffix}";
            }

            fullPaths = new string[extensions.Length];
            for (var i = 0; i < extensions.Length; i++)
            {
                fullPaths[i] = Path.GetFullPath(Path.Combine(RootPath, candidate + extensions[i]));
            }

            foreach (var fullPath in fullPaths)
            {
                AddNormalizedReservationLocked(fullPath);
            }
        }

        var reservation = new WriteReservation(
            remainingBytesBeforeReservation: 0,
            releaseBytes: null,
            releasePaths: () => ReleaseReservedPaths(fullPaths));

        return (candidate, reservation);
    }

    public WriteReservation ReserveWrite(long bytes, params string[] paths)
    {
        var reserve = Math.Max(0, bytes);
        var normalizedPaths = NormalizePaths(paths);

        if (normalizedPaths.Length > 0)
        {
            lock (_reservationLock)
            {
                foreach (var fullPath in normalizedPaths)
                {
                    AddNormalizedReservationLocked(fullPath);
                }
            }
        }

        long remainingBefore = 0;
        var deleted = false;
        var bytesReserved = false;

        try
        {
            if (reserve > 0)
            {
                lock (_quotaLock)
                {
                    remainingBefore = EnsureLocalSpaceLocked(reserve, out deleted);
                    Interlocked.Add(ref _reservedBytes, reserve);
                    bytesReserved = true;
                }

                if (deleted)
                {
                    RaiseStorageChangedSafely();
                }

                // Enforce global cap and physical free disk space outside _quotaLock to keep lock
                // ordering strictly one-way, rolling back both bytes and paths on rejection.
                _ensureGlobalCapacity?.Invoke(reserve, true);
                EnsureHostFreeDiskSpace(reserve);
            }
        }
        catch
        {
            if (bytesReserved)
            {
                ReleaseReservedBytes(reserve);
            }

            if (normalizedPaths.Length > 0)
            {
                ReleaseReservedPaths(normalizedPaths);
            }

            throw;
        }

        Action? releaseBytes = bytesReserved
            ? () =>
            {
                ReleaseReservedBytes(reserve);
                Interlocked.Exchange(ref _cachedUsedBytes, -1);
            }
            : null;

        Action? releasePaths = normalizedPaths.Length > 0
            ? () => ReleaseReservedPaths(normalizedPaths)
            : null;

        return new WriteReservation(remainingBefore, releaseBytes, releasePaths);
    }

    public bool IsPathReserved(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var normalized = Path.GetFullPath(fullPath);
        lock (_reservationLock)
        {
            return IsPathReservedLocked(normalized);
        }
    }

    public IReadOnlySet<string> GetReservedPaths()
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

    public void EnsureSpaceAvailable(long requiredBytes)
    {
        var incoming = Math.Max(0, requiredBytes);
        bool deleted;

        lock (_quotaLock)
        {
            _ = EnsureLocalSpaceLocked(incoming, out deleted);
        }

        if (deleted)
        {
            // EnsureLocalSpaceLocked already refreshed _cachedUsedBytes after deleting files.
            RaiseStorageChangedSafely();
        }

        // Check global capacity and physical free disk space strictly outside _quotaLock so
        // cross-workspace cleanup can never invert lock ordering with another workspace's _quotaLock.
        if (incoming > 0)
        {
            _ensureGlobalCapacity?.Invoke(incoming, false);
            EnsureHostFreeDiskSpace(incoming);
        }
    }

    public void VerifyWithinQuota()
    {
        EnsureSpaceAvailable(0);
        _ensureGlobalCapacity?.Invoke(0, false);
    }

    public void NotifyStorageChanged()
    {
        Interlocked.Exchange(ref _cachedUsedBytes, -1);
        RaiseStorageChangedSafely();
    }

    private void ReleaseReservedPaths(IReadOnlyList<string> normalizedPaths)
    {
        lock (_reservationLock)
        {
            foreach (var fullPath in normalizedPaths)
            {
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

    private void ReleaseReservedBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_quotaLock)
        {
            var remaining = Math.Max(0, Interlocked.Read(ref _reservedBytes) - bytes);
            Interlocked.Exchange(ref _reservedBytes, remaining);
        }
    }

    private void AddNormalizedReservationLocked(string fullPath)
    {
        _reservedPaths[fullPath] = _reservedPaths.TryGetValue(fullPath, out var count) ? count + 1 : 1;
    }

    private static string[] NormalizePaths(string[] paths)
    {
        if (paths.Length == 0)
        {
            return [];
        }

        var normalized = new List<string>(paths.Length);
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                normalized.Add(Path.GetFullPath(path));
            }
        }

        return normalized.Count == 0 ? [] : [.. normalized];
    }

    private long EnsureLocalSpaceLocked(long incoming, out bool deleted)
    {
        deleted = false;
        var used = GetUsedBytes();
        var committed = used + _reservedBytes + _incomingTransfers;

        if (committed + incoming > QuotaBytes)
        {
            var overflow = committed + incoming - QuotaBytes;
            var cleaned = DeleteUnusedFilesCore(minAge: TimeSpan.Zero, bytesToFree: overflow);
            if (cleaned.FilesRemoved > 0)
            {
                deleted = true;
                used = GetUsedBytes();
                committed = used + _reservedBytes + _incomingTransfers;
            }
        }

        if (committed + incoming > QuotaBytes)
        {
            throw UserFacingException.Quota(committed, QuotaBytes);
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

        // Snapshot in strict order: disk candidates -> reserved -> referenced.
        // Because writers reserve before creating a file and add to referenced before releasing
        // the reservation, this prevents deleting an in-flight or just-completed file.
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

        var reserved = GetReservedPaths();
        var referenced = _getReferencedPaths();

        var removed = 0;
        long freed = 0;

        foreach (var file in candidates)
        {
            if (bytesToFree is > 0 && freed >= bytesToFree.Value)
            {
                break;
            }

            var fullPath = Path.GetFullPath(file.FullName);

            if (referenced.Contains(fullPath) || IsPathReserved(fullPath, reserved))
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

        PruneEmptyStagingDirectories(reserved);

        return new FileCleanupResult(removed, freed);
    }

    private void PruneEmptyStagingDirectories(IReadOnlySet<string> reserved)
    {
        var stagingRoot = Path.Combine(RootPath, StagingFolderName);
        if (!Directory.Exists(stagingRoot))
        {
            return;
        }

        try
        {
            foreach (var subDir in new DirectoryInfo(stagingRoot).EnumerateDirectories())
            {
                var fullSubDir = Path.GetFullPath(subDir.FullName);
                if (IsPathReserved(fullSubDir, reserved))
                {
                    continue;
                }

                try
                {
                    if (!subDir.EnumerateFileSystemInfos().Any())
                    {
                        subDir.Delete(recursive: false);
                    }
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
        }
    }

    private bool IsPathReservedLocked(string fullPath)
    {
        if (_reservedPaths.ContainsKey(fullPath))
        {
            return true;
        }

        foreach (var entry in _reservedPaths.Keys)
        {
            if (WorkspacePathGuard.IsWithinRoot(entry, fullPath))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsPathReserved(string fullPath, IReadOnlySet<string> reserved)
    {
        if (reserved.Contains(fullPath))
        {
            return true;
        }

        foreach (var entry in reserved)
        {
            if (WorkspacePathGuard.IsWithinRoot(entry, fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private void EnsureHostFreeDiskSpace(long requiredBytes)
    {
        var freeBytes = _getAvailableFreeSpace(RootPath);
        if (freeBytes.HasValue && freeBytes.Value < requiredBytes)
        {
            throw UserFacingException.GlobalStorageFull();
        }
    }

    private static long? TryGetDriveAvailableFreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or DriveNotFoundException)
        {
            return null;
        }
    }

    private void RaiseStorageChangedSafely() => _onChanged();
}
