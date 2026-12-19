using System.Collections.Concurrent;
using System.Diagnostics;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

public sealed class UserWorkspaceManager : IUserWorkspaceManager, IDisposable
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private const int KeyLockStripeCount = 64;

    private readonly string _baseRootPath;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
    private readonly AudioJobScheduler? _jobScheduler;
    private readonly ConcurrentDictionary<string, UserWorkspace> _workspaces = new(StringComparer.Ordinal);
    private readonly Lock[] _keyLocks = Enumerable.Range(0, KeyLockStripeCount).Select(static _ => new Lock()).ToArray();
    private readonly Lock _globalCapacityLock = new();
    private readonly Lock _guestCreationLock = new();

    public UserWorkspaceManager(
        AudioStorageOptions storageOptions,
        IYoutubeDownloader youtubeDownloader,
        TimeProvider? timeProvider = null,
        AudioLimitsOptions? limits = null,
        AudioJobScheduler? jobScheduler = null)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(storageOptions.RootPath);

        _baseRootPath = Path.GetFullPath(storageOptions.RootPath);
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _limits = limits ?? new AudioLimitsOptions();
        _jobScheduler = jobScheduler;
    }

    public IUserWorkspace GetOrCreate(string workspaceKey, string? clientIp = null)
    {
        WorkspaceKey.ThrowIfInvalid(workspaceKey);

        var keyLock = GetKeyLock(workspaceKey);
        lock (keyLock)
        {
            if (_workspaces.TryGetValue(workspaceKey, out var existing))
            {
                existing.MarkActive();
                return existing;
            }

            if (!WorkspaceKey.IsGuest(workspaceKey))
            {
                var userRootPath = Path.Combine(_baseRootPath, workspaceKey);
                var createdUser = CreateWorkspace(workspaceKey, userRootPath, ownerClientIp: null);
                _workspaces[workspaceKey] = createdUser;
                return createdUser;
            }
        }

        var normalizedIp = string.IsNullOrWhiteSpace(clientIp) ? null : clientIp.Trim();

        // Enforce live guest and per-IP workspace caps outside individual key locks so
        // evicting older guest workspaces preserves strict lock ordering (_guestCreationLock -> _keyLocks).
        lock (_guestCreationLock)
        {
            lock (keyLock)
            {
                if (_workspaces.TryGetValue(workspaceKey, out var existing))
                {
                    existing.MarkActive();
                    return existing;
                }
            }

            EnsureGuestWorkspaceCapacityLocked(workspaceKey, normalizedIp);

            lock (keyLock)
            {
                if (_workspaces.TryGetValue(workspaceKey, out var existing))
                {
                    existing.MarkActive();
                    return existing;
                }

                var guestRootPath = Path.Combine(_baseRootPath, workspaceKey);
                var createdGuest = CreateWorkspace(workspaceKey, guestRootPath, normalizedIp);
                _workspaces[workspaceKey] = createdGuest;
                return createdGuest;
            }
        }
    }

    public bool TryGet(string workspaceKey, out IUserWorkspace? workspace)
    {
        if (!WorkspaceKey.IsValid(workspaceKey))
        {
            workspace = null;
            return false;
        }

        if (_workspaces.TryGetValue(workspaceKey, out var found))
        {
            workspace = found;
            return true;
        }

        workspace = null;
        return false;
    }

    public IReadOnlyCollection<string> GetActiveWorkspaceKeys() =>
        _workspaces.Keys.ToArray();

    public Task<GuestAdoptionResult> MoveGuestWorkspaceToUserAsync(
        string guestWorkspaceKey,
        string userWorkspaceKey,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKey.IsValid(guestWorkspaceKey) || !WorkspaceKey.IsGuest(guestWorkspaceKey))
        {
            return Task.FromResult(default(GuestAdoptionResult));
        }

        if (!WorkspaceKey.IsValid(userWorkspaceKey) || !WorkspaceKey.IsUser(userWorkspaceKey))
        {
            throw new ArgumentException($"Invalid user workspace key '{userWorkspaceKey}'.", nameof(userWorkspaceKey));
        }

        return Task.Run(() =>
        {
            // Always acquire lock stripes in canonical index order to prevent deadlocks
            // and keep directory moves/deletions atomic against concurrent GetOrCreate/cleanup.
            var guestIndex = GetKeyLockIndex(guestWorkspaceKey);
            var userIndex = GetKeyLockIndex(userWorkspaceKey);
            var firstLock = _keyLocks[Math.Min(guestIndex, userIndex)];
            var secondLock = _keyLocks[Math.Max(guestIndex, userIndex)];

            lock (firstLock)
            lock (secondLock)
            {
                var guestRootPath = Path.Combine(_baseRootPath, guestWorkspaceKey);
                _workspaces.TryRemove(guestWorkspaceKey, out var guestWorkspace);

                var shouldDeleteGuestDirectory = true;
                try
                {
                    var hasGuestFiles = guestWorkspace is not null && guestWorkspace.AudioService.HasTracks;
                    if (!hasGuestFiles && !Directory.Exists(guestRootPath))
                    {
                        return default;
                    }

                    if (!_workspaces.TryGetValue(userWorkspaceKey, out var userWorkspace))
                    {
                        var userRootPath = Path.Combine(_baseRootPath, userWorkspaceKey);
                        userWorkspace = CreateWorkspace(userWorkspaceKey, userRootPath, ownerClientIp: null);
                        _workspaces[userWorkspaceKey] = userWorkspace;
                    }

                    userWorkspace.MarkActive();
                    var (allMigrated, result) = MoveGuestContentsIntoUserWorkspace(
                        guestWorkspace,
                        guestRootPath,
                        userWorkspace,
                        cancellationToken);
                    shouldDeleteGuestDirectory = allMigrated;
                    userWorkspace.NotifyStorageChanged();
                    return result;
                }
                finally
                {
                    guestWorkspace?.Close();
                    if (shouldDeleteGuestDirectory)
                    {
                        TryDeleteDirectory(guestRootPath);
                    }
                }
            }
        }, cancellationToken);
    }

    public Task<int> RemoveInactiveWorkspacesAsync(
        TimeSpan guestIdleTimeout,
        TimeSpan userIdleTimeout,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var now = _timeProvider.GetUtcNow();
            var removedCount = 0;

            foreach (var key in _workspaces.Keys.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var keyLock = GetKeyLock(key);
                lock (keyLock)
                {
                    if (!_workspaces.TryGetValue(key, out var workspace))
                    {
                        continue;
                    }

                    var guestLifetimeExpired = workspace.IsGuest
                        && (now - workspace.CreatedUtc >= _limits.GuestMaxLifetime);

                    if (!guestLifetimeExpired)
                    {
                        if (workspace.ActiveTabs > 0)
                        {
                            continue;
                        }

                        var timeout = workspace.IsGuest ? guestIdleTimeout : userIdleTimeout;
                        if (now - workspace.LastAccessedUtc < timeout)
                        {
                            continue;
                        }
                    }

                    if (_workspaces.TryRemove(key, out var removed))
                    {
                        removed.Close();
                        TryDeleteDirectory(removed.RootPath);
                        removedCount++;
                    }
                }
            }

            return removedCount;
        }, cancellationToken);
    }

    public Task<int> DeleteOrphanedDirectoriesAsync(
        TimeSpan orphanIdleTimeout,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(_baseRootPath))
            {
                return 0;
            }

            var cutoffUtc = _timeProvider.GetUtcNow().UtcDateTime - orphanIdleTimeout;
            var deletedCount = 0;

            foreach (var directory in new DirectoryInfo(_baseRootPath).EnumerateDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var name = directory.Name;
                if (!WorkspaceKey.IsValid(name))
                {
                    continue;
                }

                var keyLock = GetKeyLock(name);
                lock (keyLock)
                {
                    if (_workspaces.ContainsKey(name) || !Directory.Exists(directory.FullName))
                    {
                        continue;
                    }

                    if (GetLastActivityUtc(directory) > cutoffUtc)
                    {
                        continue;
                    }

                    if (TryDeleteDirectory(directory.FullName))
                    {
                        deletedCount++;
                    }
                }
            }

            return deletedCount;
        }, cancellationToken);
    }

    public Task RemoveWorkspaceAsync(string workspaceKey, CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKey.IsValid(workspaceKey))
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            var keyLock = GetKeyLock(workspaceKey);
            lock (keyLock)
            {
                if (_workspaces.TryRemove(workspaceKey, out var removed))
                {
                    removed.Close();
                }

                TryDeleteDirectory(Path.Combine(_baseRootPath, workspaceKey));
            }
        }, cancellationToken);
    }

    public Task<FileCleanupResult> DeleteUnusedFilesAsync(
        TimeSpan minAge,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var totalRemoved = 0;
            long totalFreed = 0;

            foreach (var key in _workspaces.Keys.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!_workspaces.TryGetValue(key, out var workspace))
                {
                    continue;
                }

                var cleaned = workspace.DeleteUnusedFiles(minAge);
                totalRemoved += cleaned.FilesRemoved;
                totalFreed += cleaned.BytesFreed;
            }

            return new FileCleanupResult(totalRemoved, totalFreed);
        }, cancellationToken);
    }

    public void Dispose()
    {
        foreach (var key in _workspaces.Keys.ToArray())
        {
            var keyLock = GetKeyLock(key);
            lock (keyLock)
            {
                if (_workspaces.TryRemove(key, out var workspace))
                {
                    workspace.Close();
                }
            }
        }
    }

    private UserWorkspace CreateWorkspace(string workspaceKey, string rootPath, string? ownerClientIp)
    {
        var isGuest = WorkspaceKey.IsGuest(workspaceKey);
        return new UserWorkspace(
            workspaceKey,
            rootPath,
            _youtubeDownloader,
            _timeProvider,
            _limits,
            _jobScheduler,
            additionalBytes => EnsureGlobalCapacity(workspaceKey, additionalBytes, isGuest),
            ownerClientIp);
    }

    private void EnsureGuestWorkspaceCapacityLocked(string incomingWorkspaceKey, string? clientIp)
    {
        if (clientIp is not null)
        {
            var perIpCount = CountLiveGuests(clientIp);
            if (perIpCount >= _limits.MaxGuestWorkspacesPerIp)
            {
                EvictEligibleGuestWorkspaces(
                    excludeKey: incomingWorkspaceKey,
                    filterClientIp: clientIp,
                    maxToEvict: perIpCount - _limits.MaxGuestWorkspacesPerIp + 1);

                if (CountLiveGuests(clientIp) >= _limits.MaxGuestWorkspacesPerIp)
                {
                    throw AudioLimitExceededException.TooManyGuestWorkspaces();
                }
            }
        }

        var totalGuests = CountLiveGuests(filterClientIp: null);
        if (totalGuests >= _limits.MaxLiveGuestWorkspaces)
        {
            EvictEligibleGuestWorkspaces(
                excludeKey: incomingWorkspaceKey,
                filterClientIp: null,
                maxToEvict: totalGuests - _limits.MaxLiveGuestWorkspaces + 1);

            if (CountLiveGuests(filterClientIp: null) >= _limits.MaxLiveGuestWorkspaces)
            {
                throw AudioLimitExceededException.TooManyGuestWorkspaces();
            }
        }
    }

    private int CountLiveGuests(string? filterClientIp)
    {
        var count = 0;
        foreach (var workspace in _workspaces.Values)
        {
            if (!workspace.IsGuest)
            {
                continue;
            }

            if (filterClientIp is not null
                && !string.Equals(workspace.OwnerClientIp, filterClientIp, StringComparison.Ordinal))
            {
                continue;
            }

            count++;
        }

        return count;
    }

    private List<UserWorkspace> GetEligibleGuestEvictionCandidates(string? excludeKey, string? filterClientIp)
    {
        var now = _timeProvider.GetUtcNow();
        var idleGuests = new List<UserWorkspace>();
        var expiredActiveGuests = new List<UserWorkspace>();

        foreach (var workspace in _workspaces.Values)
        {
            if (!workspace.IsGuest)
            {
                continue;
            }

            if (excludeKey is not null
                && string.Equals(workspace.WorkspaceKey, excludeKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (filterClientIp is not null
                && !string.Equals(workspace.OwnerClientIp, filterClientIp, StringComparison.Ordinal))
            {
                continue;
            }

            if (workspace.ActiveTabs <= 0)
            {
                idleGuests.Add(workspace);
            }
            else if (now - workspace.CreatedUtc >= _limits.GuestMaxLifetime)
            {
                expiredActiveGuests.Add(workspace);
            }
        }

        idleGuests.Sort(static (a, b) =>
        {
            var cmp = a.LastAccessedUtc.CompareTo(b.LastAccessedUtc);
            return cmp != 0 ? cmp : a.CreatedUtc.CompareTo(b.CreatedUtc);
        });
        expiredActiveGuests.Sort(static (a, b) => a.CreatedUtc.CompareTo(b.CreatedUtc));

        idleGuests.AddRange(expiredActiveGuests);
        return idleGuests;
    }

    private int EvictEligibleGuestWorkspaces(string? excludeKey, string? filterClientIp, int maxToEvict)
    {
        var evicted = 0;
        foreach (var candidate in GetEligibleGuestEvictionCandidates(excludeKey, filterClientIp))
        {
            if (evicted >= maxToEvict)
            {
                break;
            }

            if (TryEvictGuestWorkspace(candidate.WorkspaceKey, out _))
            {
                evicted++;
            }
        }

        return evicted;
    }

    private long EvictEligibleGuestWorkspacesForBytes(string? excludeKey, long bytesToFree)
    {
        long reclaimed = 0;
        foreach (var candidate in GetEligibleGuestEvictionCandidates(excludeKey, filterClientIp: null))
        {
            if (reclaimed >= bytesToFree)
            {
                break;
            }

            if (TryEvictGuestWorkspace(candidate.WorkspaceKey, out var freed))
            {
                reclaimed += freed;
            }
        }

        return reclaimed;
    }

    private bool TryEvictGuestWorkspace(string workspaceKey, out long freedBytes)
    {
        freedBytes = 0;
        var keyLock = GetKeyLock(workspaceKey);
        lock (keyLock)
        {
            if (!_workspaces.TryGetValue(workspaceKey, out var workspace) || !workspace.IsGuest)
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            if (workspace.ActiveTabs > 0 && now - workspace.CreatedUtc < _limits.GuestMaxLifetime)
            {
                return false;
            }

            freedBytes = StorageFileHelper.GetDirectorySizeBytes(workspace.RootPath);
            if (_workspaces.TryRemove(workspaceKey, out var removed))
            {
                removed.Close();
                TryDeleteDirectory(removed.RootPath);
                return true;
            }
        }

        return false;
    }

    private long GetGuestDiskUsageBytes()
    {
        if (!Directory.Exists(_baseRootPath))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var directory in new DirectoryInfo(_baseRootPath).EnumerateDirectories())
            {
                if (WorkspaceKey.IsValid(directory.Name) && WorkspaceKey.IsGuest(directory.Name))
                {
                    total += StorageFileHelper.GetDirectorySizeBytes(directory.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            return total;
        }

        return total;
    }

    private void EnsureGlobalCapacity(string requestingWorkspaceKey, long additionalBytes, bool isGuest)
    {
        var maxGlobalBytes = _limits.MaxGlobalStorageBytes;
        if (maxGlobalBytes <= 0)
        {
            return;
        }

        var incoming = Math.Max(0, additionalBytes);

        // Enforce the aggregate guest storage budget first so guests cannot crowd out signed-in users.
        if (isGuest)
        {
            EnsureGuestStorageCapacity(requestingWorkspaceKey, incoming);
        }

        // Fast O(workspaces) in-memory check avoids walking the filesystem on the hot path
        // while still accounting for in-flight space reservations across concurrent uploads.
        long cachedTotal = 0;
        foreach (var workspace in _workspaces.Values)
        {
            cachedTotal += Math.Max(0, workspace.CachedCommittedBytes);
        }

        if (cachedTotal + incoming <= maxGlobalBytes)
        {
            return;
        }

        // Only verify from disk and reclaim unreferenced files / evict eligible guests when approaching the global cap.
        // Called strictly outside any workspace _quotaLock, so _globalCapacityLock cannot deadlock.
        lock (_globalCapacityLock)
        {
            var totalUsed = StorageFileHelper.GetDirectorySizeBytes(_baseRootPath);
            if (totalUsed + incoming <= maxGlobalBytes)
            {
                return;
            }

            var needed = totalUsed + incoming - maxGlobalBytes;
            long reclaimed = 0;

            // Reclaim unreferenced files from guests first, then signed-in users.
            foreach (var workspace in _workspaces.Values.OrderByDescending(static w => w.IsGuest))
            {
                if (reclaimed >= needed)
                {
                    break;
                }

                var cleaned = workspace.DeleteUnusedFiles(minAge: TimeSpan.Zero, bytesToFree: needed - reclaimed);
                reclaimed += cleaned.BytesFreed;
            }

            totalUsed = StorageFileHelper.GetDirectorySizeBytes(_baseRootPath);
            if (totalUsed + incoming <= maxGlobalBytes)
            {
                return;
            }

            // Still over cap: evict oldest idle guest workspaces first, then TTL-expired guests.
            // Signed-in user workspaces are never evicted.
            needed = totalUsed + incoming - maxGlobalBytes;
            EvictEligibleGuestWorkspacesForBytes(requestingWorkspaceKey, needed);

            totalUsed = StorageFileHelper.GetDirectorySizeBytes(_baseRootPath);
            if (totalUsed + incoming > maxGlobalBytes)
            {
                throw AudioLimitExceededException.GlobalStorageFull();
            }
        }
    }

    private void EnsureGuestStorageCapacity(string requestingWorkspaceKey, long incoming)
    {
        var maxGuestBytes = _limits.MaxGuestStorageBytes;
        if (maxGuestBytes <= 0)
        {
            return;
        }

        long cachedGuestTotal = 0;
        foreach (var workspace in _workspaces.Values)
        {
            if (workspace.IsGuest)
            {
                cachedGuestTotal += Math.Max(0, workspace.CachedCommittedBytes);
            }
        }

        if (cachedGuestTotal + incoming <= maxGuestBytes)
        {
            return;
        }

        lock (_globalCapacityLock)
        {
            var guestUsed = GetGuestDiskUsageBytes();
            if (guestUsed + incoming <= maxGuestBytes)
            {
                return;
            }

            var needed = guestUsed + incoming - maxGuestBytes;
            long reclaimed = 0;
            foreach (var workspace in _workspaces.Values)
            {
                if (!workspace.IsGuest)
                {
                    continue;
                }

                if (reclaimed >= needed)
                {
                    break;
                }

                var cleaned = workspace.DeleteUnusedFiles(minAge: TimeSpan.Zero, bytesToFree: needed - reclaimed);
                reclaimed += cleaned.BytesFreed;
            }

            guestUsed = GetGuestDiskUsageBytes();
            if (guestUsed + incoming <= maxGuestBytes)
            {
                return;
            }

            needed = guestUsed + incoming - maxGuestBytes;
            EvictEligibleGuestWorkspacesForBytes(requestingWorkspaceKey, needed);

            guestUsed = GetGuestDiskUsageBytes();
            if (guestUsed + incoming > maxGuestBytes)
            {
                throw AudioLimitExceededException.GlobalStorageFull();
            }
        }
    }

    private Lock GetKeyLock(string workspaceKey) =>
        _keyLocks[GetKeyLockIndex(workspaceKey)];

    private static int GetKeyLockIndex(string workspaceKey) =>
        (int)((uint)StringComparer.Ordinal.GetHashCode(workspaceKey) % KeyLockStripeCount);

    private static (bool AllFilesMigrated, GuestAdoptionResult Result) MoveGuestContentsIntoUserWorkspace(
        UserWorkspace? guestWorkspace,
        string guestRootPath,
        UserWorkspace userWorkspace,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(userWorkspace.RootPath);

        var existingUserPaths = userWorkspace.AudioService
            .GetTracks()
            .Where(f => !string.IsNullOrWhiteSpace(f.FullPath))
            .Select(f => Path.GetFullPath(f.FullPath))
            .ToHashSet(PathComparer);

        var trackOrderByPath = new Dictionary<string, int>(PathComparer);
        if (guestWorkspace is not null)
        {
            foreach (var track in guestWorkspace.AudioService.GetTracks())
            {
                if (!string.IsNullOrWhiteSpace(track.FullPath))
                {
                    trackOrderByPath[Path.GetFullPath(track.FullPath)] = track.Id;
                }
            }
        }

        var remainingQuotaBytes = Math.Max(0, userWorkspace.QuotaBytes - userWorkspace.GetUsedBytes());
        var movedMap = new Dictionary<string, (string NewFileName, string NewFullPath)>(PathComparer);
        var allFilesMigrated = true;
        var filesMoved = 0;
        var filesDroppedForQuota = 0;
        long bytesDroppedForQuota = 0;

        if (Directory.Exists(guestRootPath))
        {
            // Move newest guest files first so quota-bounded adoption keeps the user's most recent work.
            var guestDiskFiles = new DirectoryInfo(guestRootPath)
                .EnumerateFiles()
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .ThenByDescending(f => trackOrderByPath.TryGetValue(Path.GetFullPath(f.FullName), out var id) ? id : -1)
                .ThenBy(static f => f.Name, StringComparer.Ordinal)
                .ToList();

            foreach (var fileInfo in guestDiskFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var sourcePath = fileInfo.FullName;
                var baseName = Path.GetFileNameWithoutExtension(sourcePath);
                var extension = Path.GetExtension(sourcePath);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    continue;
                }

                long fileLength;
                try
                {
                    fileLength = fileInfo.Length;
                }
                catch (IOException)
                {
                    continue;
                }

                if (fileLength > remainingQuotaBytes)
                {
                    filesDroppedForQuota++;
                    bytesDroppedForQuota += fileLength;
                    StorageFileHelper.TryDeleteFile(sourcePath);
                    continue;
                }

                var uniqueBaseName = userWorkspace.ReserveUniqueFileName(
                    baseName,
                    path => existingUserPaths.Contains(path),
                    extension);
                var destinationPath = Path.Combine(userWorkspace.RootPath, uniqueBaseName + extension);

                try
                {
                    MoveOrCopyFile(sourcePath, destinationPath);
                    existingUserPaths.Add(Path.GetFullPath(destinationPath));
                    movedMap[Path.GetFullPath(sourcePath)] = (uniqueBaseName, destinationPath);
                    remainingQuotaBytes = Math.Max(0, remainingQuotaBytes - fileLength);
                    filesMoved++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    allFilesMigrated = false;
                    StorageFileHelper.TryDeleteFile(destinationPath);
                    Debug.WriteLine($"Could not move guest file '{sourcePath}' to '{destinationPath}': {ex.Message}");
                }
                finally
                {
                    userWorkspace.ReleaseReservedPaths(destinationPath);
                }
            }
        }

        var adoptionResult = new GuestAdoptionResult(filesMoved, filesDroppedForQuota, bytesDroppedForQuota);

        if (guestWorkspace is null)
        {
            return (allFilesMigrated, adoptionResult);
        }

        var guestFiles = guestWorkspace.AudioService.GetTracks();
        if (guestFiles.Count == 0)
        {
            return (allFilesMigrated, adoptionResult);
        }

        var guestCurrent = guestWorkspace.AudioService.GetCurrentTrack();
        var imported = new List<AudioFile>(guestFiles.Count);
        AudioFile? importedCurrent = null;

        foreach (var sourceFile in guestFiles)
        {
            var fullSourcePath = string.IsNullOrWhiteSpace(sourceFile.FullPath)
                ? string.Empty
                : Path.GetFullPath(sourceFile.FullPath);

            if (string.IsNullOrEmpty(fullSourcePath)
                || !movedMap.TryGetValue(fullSourcePath, out var moved))
            {
                continue;
            }

            var copy = sourceFile.Clone();
            copy.DirectoryPath = userWorkspace.RootPath;
            copy.FileNameWithoutExtension = moved.NewFileName;

            if (!File.Exists(copy.FullPath))
            {
                continue;
            }

            imported.Add(copy);

            if (guestCurrent is not null && guestCurrent.Id == sourceFile.Id)
            {
                importedCurrent = copy;
            }
        }

        if (imported.Count > 0)
        {
            userWorkspace.AudioService.ImportTracks(imported, importedCurrent);
        }

        return (allFilesMigrated, adoptionResult);
    }

    private static DateTime GetLastActivityUtc(DirectoryInfo directory)
    {
        var latest = directory.LastWriteTimeUtc;

        try
        {
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (file.LastWriteTimeUtc > latest)
                {
                    latest = file.LastWriteTimeUtc;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return latest;
    }

    private static void MoveOrCopyFile(string sourcePath, string destinationPath)
    {
        try
        {
            File.Move(sourcePath, destinationPath);
        }
        catch (IOException)
        {
            // If the source is currently open for streaming (read-shared), copy it
            // into the user workspace and attempt best-effort cleanup of the source.
            File.Copy(sourcePath, destinationPath, overwrite: false);
            StorageFileHelper.TryDeleteFile(sourcePath);
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (IOException ex)
        {
            Debug.WriteLine($"Could not delete workspace directory '{path}': {ex.Message}");
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"Permission denied deleting workspace directory '{path}': {ex.Message}");
            return false;
        }
    }
}
