using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

public sealed partial class UserWorkspace
{
    internal const string StagingFolderName = ".dl";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private readonly IStorageBudget? _storageBudget;

    // Lock order: CapacityLock -> RegistryLock -> _reservationLock -> _quotaLock.
    // CapacityLock -> AudioLibrary._sync -> _reservationLock. Never enter
    // the library under a path lock or invoke library subscribers under the capacity lock.
    // _quotaLock covers arithmetic only. Do not enter the manager while holding it.
    private readonly Lock _reservationLock = new();
    private readonly Lock _quotaLock = new();
    private readonly Dictionary<string, int> _reservedPaths = new(PathComparer);
    private long _writeBytes;
    private long _pendingWriteBytes;
    private long _importBytes;

    public string RootPath { get; }
    public long QuotaBytes { get; }
    public long UsedBytes => _library.TotalSizeBytes;

    // Files already written still count toward quota, but the OS has deducted them from free space.
    internal long PendingWriteBytes => Interlocked.Read(ref _pendingWriteBytes);

    // Imports are already charged to the guest on disk and globally until ownership changes.
    internal long WriteBytes => Interlocked.Read(ref _writeBytes);
    internal long ReservedBytes => WriteBytes + Interlocked.Read(ref _importBytes);

    internal long CommittedBytes
    {
        get
        {
            lock (_capacityLock)
            {
                return ReservedBytes + UsedBytes;
            }
        }
    }

    internal void EnsureCanFit(long bytes)
    {
        EnsureOpen();
        var incoming = Math.Max(0, bytes);
        var committed = CommittedBytes;
        if (incoming > QuotaBytes - committed)
        {
            throw UserFacingException.Quota(committed, QuotaBytes);
        }

        _storageBudget?.EnsureCanFit(this, incoming);
    }

    private void ChangeReservedBytes(long delta, long pendingDelta)
    {
        if (delta > 0 && _storageBudget is not null)
        {
            _storageBudget.ReserveBytes(this, delta, pendingDelta);
            return;
        }

        ChangeLocalWriteBytes(delta, pendingDelta);
    }

    internal void ChangeLocalWriteBytes(long delta, long pendingDelta)
    {
        lock (_quotaLock)
        {
            if (delta > 0)
            {
                EnsureOpen();
            }

            var committed = UsedBytes + _writeBytes + _importBytes;
            if (delta > 0 && delta > QuotaBytes - committed)
            {
                throw UserFacingException.Quota(committed, QuotaBytes);
            }

            _writeBytes += delta;
            _pendingWriteBytes += pendingDelta;
            System.Diagnostics.Debug.Assert(_pendingWriteBytes >= 0 && _pendingWriteBytes <= _writeBytes);
        }
    }

    internal WriteReservation? TryReserveForImport(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_quotaLock)
        {
            EnsureOpen();
            if (bytes > QuotaBytes - UsedBytes - _writeBytes - _importBytes)
            {
                return null;
            }

            _importBytes += bytes;
        }

        return new WriteReservation(bytes, (delta, _) => ReleaseImportBytes(delta), releasePaths: null);
    }

    private void ReleaseImportBytes(long delta)
    {
        // A transfer is sized from a finished file. Its reservation can only shrink.
        ArgumentOutOfRangeException.ThrowIfGreaterThan(delta, 0L);
        lock (_quotaLock)
        {
            _importBytes += delta;
            System.Diagnostics.Debug.Assert(_importBytes >= 0);
        }
    }

    internal bool HasReservedPaths
    {
        get
        {
            lock (_reservationLock)
            {
                return _reservedPaths.Count > 0;
            }
        }
    }

    internal (string BaseName, WriteReservation Reservation) ReserveUniqueFileName(
        string baseName,
        params string[] extensions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        if (extensions.Length == 0)
        {
            throw new ArgumentException("At least one extension is required.", nameof(extensions));
        }

        // Snapshot referenced library paths BEFORE acquiring _reservationLock so we never
        // invert lock ordering with AudioLibrary._sync -> _reservationLock.
        var referenced = _library.GetReferencedPaths();
        string candidate;
        string[] fullPaths;

        lock (_reservationLock)
        {
            EnsureOpen();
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

        var reservation = new WriteReservation(0, ChangeReservedBytes, () => ReleaseReservedPaths(fullPaths));
        return (candidate, reservation);
    }

    internal WriteReservation ReserveWrite(long bytes, params string[] paths)
    {
        EnsureOpen();
        var reserve = Math.Max(0, bytes);
        var normalizedPaths = NormalizePaths(paths);

        if (normalizedPaths.Length > 0)
        {
            lock (_reservationLock)
            {
                EnsureOpen();
                foreach (var fullPath in normalizedPaths)
                {
                    AddNormalizedReservationLocked(fullPath);
                }
            }
        }

        Action? releasePaths = normalizedPaths.Length > 0 ? () => ReleaseReservedPaths(normalizedPaths) : null;
        try
        {
            if (reserve > 0)
            {
                ChangeReservedBytes(reserve, reserve);
            }

            return new WriteReservation(reserve, ChangeReservedBytes, releasePaths);
        }
        catch
        {
            releasePaths?.Invoke();
            throw;
        }
    }

    internal bool IsPathReserved(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var normalized = Path.GetFullPath(fullPath);
        lock (_reservationLock)
        {
            return IsPathReserved(normalized, _reservedPaths.Keys);
        }
    }

    internal IReadOnlySet<string> GetReservedPaths()
    {
        lock (_reservationLock)
        {
            return _reservedPaths.Keys.ToHashSet(PathComparer);
        }
    }

    internal long MeasureDiskBytes() => StorageFileHelper.GetDirectorySizeBytes(RootPath);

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

    internal FileCleanupResult DeleteUnusedFiles(TimeSpan minAge)
    {
        if (IsClosed || IsSealedForAdoption || !Directory.Exists(RootPath))
        {
            return default;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoffUtc = StorageFileHelper.GetAgeCutoffUtc(nowUtc, minAge);

        // Snapshot in strict order: disk candidates -> reserved -> referenced.
        // Because writers reserve before creating a file and add to referenced before releasing
        // the reservation, this prevents deleting an in-flight or just-completed file.
        List<FileInfo> candidates;
        try
        {
            candidates = new DirectoryInfo(RootPath)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .ToList();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            return default;
        }

        var reserved = GetReservedPaths();
        var referenced = _library.GetReferencedPaths();

        var removed = 0;
        long freed = 0;

        foreach (var file in candidates)
        {
            var fullPath = Path.GetFullPath(file.FullName);

            if (referenced.Contains(fullPath) || IsPathReserved(fullPath, reserved))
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

        PruneEmptyStagingDirectories();

        return new FileCleanupResult(removed, freed);
    }

    private void PruneEmptyStagingDirectories()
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
                // This enumeration can see directories created after the candidate snapshot.
                if (IsPathReserved(fullSubDir))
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

    internal static bool IsPathReserved(string fullPath, IEnumerable<string> reserved)
    {
        foreach (var entry in reserved)
        {
            if (PathComparer.Equals(entry, fullPath) || WorkspacePathGuard.IsWithinRoot(entry, fullPath))
            {
                return true;
            }
        }

        return false;
    }
}
