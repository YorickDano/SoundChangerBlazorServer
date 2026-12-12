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
    private static readonly StringComparer PathComparer = FileSystemPathComparison.Comparer;

    private readonly string _baseRootPath;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
    private readonly AudioJobScheduler? _jobScheduler;
    private readonly ConcurrentDictionary<string, UserWorkspace> _workspaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lock> _keyLocks = new(StringComparer.Ordinal);
    private readonly Lock _globalEvictionLock = new();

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

    public IUserWorkspace GetOrCreate(string workspaceKey)
    {
        ValidateWorkspaceKey(workspaceKey);

        var keyLock = GetKeyLock(workspaceKey);
        lock (keyLock)
        {
            if (_workspaces.TryGetValue(workspaceKey, out var existing))
            {
                existing.Touch();
                return existing;
            }

            var rootPath = Path.Combine(_baseRootPath, workspaceKey);
            var created = CreateWorkspace(workspaceKey, rootPath);
            _workspaces[workspaceKey] = created;
            return created;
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

    public Task AdoptGuestWorkspaceAsync(
        string guestWorkspaceKey,
        string userWorkspaceKey,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKey.IsValid(guestWorkspaceKey) || !WorkspaceKey.IsGuest(guestWorkspaceKey))
        {
            return Task.CompletedTask;
        }

        if (!WorkspaceKey.IsValid(userWorkspaceKey) || !WorkspaceKey.IsUser(userWorkspaceKey))
        {
            throw new ArgumentException($"Invalid user workspace key '{userWorkspaceKey}'.", nameof(userWorkspaceKey));
        }

        return Task.Run(() =>
        {
            // Always acquire per-key locks in canonical order to prevent deadlocks
            // and keep directory moves/deletions atomic against concurrent GetOrCreate/eviction.
            var (firstKey, secondKey) = StringComparer.Ordinal.Compare(guestWorkspaceKey, userWorkspaceKey) <= 0
                ? (guestWorkspaceKey, userWorkspaceKey)
                : (userWorkspaceKey, guestWorkspaceKey);

            var firstLock = GetKeyLock(firstKey);
            var secondLock = GetKeyLock(secondKey);

            lock (firstLock)
            lock (secondLock)
            {
                var guestRootPath = Path.Combine(_baseRootPath, guestWorkspaceKey);
                _workspaces.TryRemove(guestWorkspaceKey, out var guestWorkspace);

                var shouldDeleteGuestDirectory = true;
                try
                {
                    var hasGuestFiles = guestWorkspace is not null && guestWorkspace.AudioService.Any();
                    if (!hasGuestFiles && !Directory.Exists(guestRootPath))
                    {
                        return;
                    }

                    if (!_workspaces.TryGetValue(userWorkspaceKey, out var userWorkspace))
                    {
                        var userRootPath = Path.Combine(_baseRootPath, userWorkspaceKey);
                        userWorkspace = CreateWorkspace(userWorkspaceKey, userRootPath);
                        _workspaces[userWorkspaceKey] = userWorkspace;
                    }

                    userWorkspace.Touch();
                    shouldDeleteGuestDirectory = MoveGuestContentsIntoUserWorkspace(
                        guestWorkspace,
                        guestRootPath,
                        userWorkspace,
                        cancellationToken);
                    userWorkspace.NotifyStorageChanged();
                }
                finally
                {
                    guestWorkspace?.Dispose();
                    if (shouldDeleteGuestDirectory)
                    {
                        TryDeleteDirectory(guestRootPath);
                    }
                }
            }
        }, cancellationToken);
    }

    public Task<int> EvictIdleWorkspacesAsync(
        TimeSpan guestIdleTimeout,
        TimeSpan userIdleTimeout,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var now = _timeProvider.GetUtcNow();
            var evictedCount = 0;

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

                    if (workspace.ActiveCircuits > 0)
                    {
                        continue;
                    }

                    var timeout = workspace.IsGuest ? guestIdleTimeout : userIdleTimeout;
                    if (now - workspace.LastAccessedUtc < timeout)
                    {
                        continue;
                    }

                    if (_workspaces.TryRemove(key, out var removed))
                    {
                        removed.Dispose();
                        TryDeleteDirectory(removed.RootPath);
                        evictedCount++;
                    }
                }
            }

            return evictedCount;
        }, cancellationToken);
    }

    public Task<int> SweepOrphanedDirectoriesAsync(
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
                if (WorkspaceKey.IsValid(name))
                {
                    var keyLock = GetKeyLock(name);
                    lock (keyLock)
                    {
                        if (_workspaces.ContainsKey(name) || !directory.Exists)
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
                else if (GetLastActivityUtc(directory) <= cutoffUtc
                         && TryDeleteDirectory(directory.FullName))
                {
                    deletedCount++;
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
                    removed.Dispose();
                }

                TryDeleteDirectory(Path.Combine(_baseRootPath, workspaceKey));
            }
        }, cancellationToken);
    }

    public Task<WorkspaceSweepResult> SweepUnreferencedFilesAsync(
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

                var swept = workspace.EvictUnreferencedFiles(minAge);
                totalRemoved += swept.FilesRemoved;
                totalFreed += swept.BytesFreed;
            }

            return new WorkspaceSweepResult(totalRemoved, totalFreed);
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
                    workspace.Dispose();
                }
            }
        }
    }

    private UserWorkspace CreateWorkspace(string workspaceKey, string rootPath) =>
        new(
            workspaceKey,
            rootPath,
            _youtubeDownloader,
            _timeProvider,
            _limits,
            _jobScheduler,
            EnsureGlobalCapacity);

    private void EnsureGlobalCapacity(long additionalBytes)
    {
        var maxGlobalBytes = _limits.MaxGlobalStorageBytes;
        if (maxGlobalBytes <= 0)
        {
            return;
        }

        var incoming = Math.Max(0, additionalBytes);

        // Fast O(workspaces) in-memory check avoids walking the filesystem on the hot path.
        long cachedTotal = 0;
        foreach (var workspace in _workspaces.Values)
        {
            cachedTotal += Math.Max(0, workspace.CachedUsedBytes);
        }

        if (cachedTotal + incoming <= maxGlobalBytes)
        {
            return;
        }

        // Only verify from disk and reclaim unreferenced files when approaching the global cap.
        // Called strictly outside any workspace _quotaLock, so _globalEvictionLock cannot deadlock.
        lock (_globalEvictionLock)
        {
            var totalUsed = DirectoryStorageUtils.GetDirectorySizeBytes(_baseRootPath);
            if (totalUsed + incoming <= maxGlobalBytes)
            {
                return;
            }

            var needed = totalUsed + incoming - maxGlobalBytes;
            long reclaimed = 0;
            foreach (var workspace in _workspaces.Values)
            {
                if (reclaimed >= needed)
                {
                    break;
                }

                var swept = workspace.EvictUnreferencedFiles(minAge: TimeSpan.Zero, bytesToFree: needed - reclaimed);
                reclaimed += swept.BytesFreed;
            }

            totalUsed = DirectoryStorageUtils.GetDirectorySizeBytes(_baseRootPath);
            if (totalUsed + incoming > maxGlobalBytes)
            {
                throw AudioLimitExceededException.GlobalStorageFull();
            }
        }
    }

    private Lock GetKeyLock(string workspaceKey) =>
        _keyLocks.GetOrAdd(workspaceKey, static _ => new Lock());

    private static bool MoveGuestContentsIntoUserWorkspace(
        UserWorkspace? guestWorkspace,
        string guestRootPath,
        UserWorkspace userWorkspace,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(userWorkspace.RootPath);

        var existingUserPaths = userWorkspace.AudioService
            .GetList()
            .Select(f => f.FilePath)
            .ToHashSet(PathComparer);

        var movedMap = new Dictionary<string, (string NewFileName, string NewFullPath)>(PathComparer);
        var allFilesMigrated = true;

        if (Directory.Exists(guestRootPath))
        {
            foreach (var sourcePath in Directory.EnumerateFiles(guestRootPath))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var baseName = Path.GetFileNameWithoutExtension(sourcePath);
                var extension = Path.GetExtension(sourcePath);
                if (string.IsNullOrWhiteSpace(baseName))
                {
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
                    existingUserPaths.Add(destinationPath);
                    movedMap[Path.GetFullPath(sourcePath)] = (uniqueBaseName, destinationPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    allFilesMigrated = false;
                    TryDeleteFile(destinationPath);
                    Debug.WriteLine($"Could not move guest file '{sourcePath}' to '{destinationPath}': {ex.Message}");
                }
                finally
                {
                    userWorkspace.ReleaseReservedPaths(destinationPath);
                }
            }
        }

        if (guestWorkspace is null)
        {
            return allFilesMigrated;
        }

        var guestFiles = guestWorkspace.AudioService.GetList();
        if (guestFiles.Count == 0)
        {
            return allFilesMigrated;
        }

        var guestCurrent = guestWorkspace.AudioService.GetCurrentFile();
        var imported = new List<AudioFile>(guestFiles.Count);
        AudioFile? importedCurrent = null;

        foreach (var sourceFile in guestFiles)
        {
            var fullSourcePath = string.IsNullOrWhiteSpace(sourceFile.FilePath)
                ? string.Empty
                : Path.GetFullPath(sourceFile.FilePath);

            var copy = new AudioFile();
            sourceFile.CopyTo(copy);
            copy.WWWRootPath = userWorkspace.RootPath;

            if (!string.IsNullOrEmpty(fullSourcePath)
                && movedMap.TryGetValue(fullSourcePath, out var moved))
            {
                copy.FileName = moved.NewFileName;
            }

            if (!File.Exists(copy.FilePath))
            {
                continue;
            }

            imported.Add(copy);

            if (guestCurrent.Created && guestCurrent.Id == sourceFile.Id)
            {
                importedCurrent = copy;
            }
        }

        if (imported.Count > 0)
        {
            userWorkspace.AudioService.ImportFiles(imported, importedCurrent);
        }

        return allFilesMigrated;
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
            TryDeleteFile(sourcePath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException ex)
        {
            Debug.WriteLine($"Could not delete file '{path}': {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"Permission denied deleting file '{path}': {ex.Message}");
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

    private static void ValidateWorkspaceKey(string workspaceKey)
    {
        if (!WorkspaceKey.IsValid(workspaceKey))
        {
            throw new ArgumentException($"Invalid workspace key '{workspaceKey}'.", nameof(workspaceKey));
        }
    }
}
