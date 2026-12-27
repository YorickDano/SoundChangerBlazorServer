using System.Collections.Concurrent;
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
    private const string TombstoneMarker = ".deleting-";
    private const int MaxPartialFailureRetries = 5;
    private const int ForcedAdoptionAttempts = 30;
    private static readonly TimeSpan AdoptionPollInterval = TimeSpan.FromSeconds(1);
    public const string UnknownClientIpKey = "unknown";

    private readonly string _baseRootPath;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
    private readonly TimeSpan _guestRevocationTtl;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly ConcurrentDictionary<string, UserWorkspace> _workspaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _activeMigrationTombstones = new(PathComparer);
    private readonly ConcurrentDictionary<string, string> _preservedFailedTombstones = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedGuestKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _adoptionsInProgress = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _pendingAdoptions = new(StringComparer.Ordinal);
    private readonly Lock[] _keyLocks = Enumerable.Range(0, KeyLockStripeCount).Select(static _ => new Lock()).ToArray();
    private readonly Lock _globalCapacityLock = new();
    private readonly Lock _guestCreationLock = new();

    public UserWorkspaceManager(
        AudioStorageOptions storageOptions,
        IYoutubeDownloader youtubeDownloader,
        AudioJobScheduler jobScheduler,
        TimeProvider? timeProvider = null,
        AudioLimitsOptions? limits = null,
        WorkspaceOptions? workspaceOptions = null)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(storageOptions.RootPath);

        _baseRootPath = Path.GetFullPath(storageOptions.RootPath);
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _limits = limits ?? new AudioLimitsOptions();
        _guestRevocationTtl = TimeSpan.FromTicks(Math.Max(
            (workspaceOptions ?? new WorkspaceOptions()).CookieLifetime.Ticks,
            _limits.GuestMaxLifetime.Ticks));
    }

    public static bool IsTombstoneDirectoryName(string? directoryName)
    {
        if (string.IsNullOrWhiteSpace(directoryName))
        {
            return false;
        }

        var markerIndex = directoryName.IndexOf(TombstoneMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex <= 0)
        {
            return false;
        }

        var keyPrefix = directoryName[..markerIndex];
        return WorkspaceKey.IsValid(keyPrefix);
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

        ThrowIfGuestKeyRevoked(workspaceKey);

        // Collapse missing/whitespace IPs into one shared bucket matching CircuitLimiter
        // and ActionRateLimiter so null-IP callers cannot bypass MaxGuestWorkspacesPerIp.
        var normalizedIp = string.IsNullOrWhiteSpace(clientIp) ? UnknownClientIpKey : clientIp.Trim();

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

                ThrowIfGuestKeyRevoked(workspaceKey);
            }

            EnsureGuestWorkspaceCapacityLocked(workspaceKey, normalizedIp);

            lock (keyLock)
            {
                if (_workspaces.TryGetValue(workspaceKey, out var existing))
                {
                    existing.MarkActive();
                    return existing;
                }

                ThrowIfGuestKeyRevoked(workspaceKey);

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

    private void ThrowIfGuestKeyRevoked(string workspaceKey)
    {
        if (IsGuestKeyRevoked(workspaceKey))
        {
            throw UserFacingException.WorkspaceExpired();
        }
    }

    public bool IsGuestKeyRevoked(string workspaceKey)
    {
        if (!WorkspaceKey.IsValid(workspaceKey) || !WorkspaceKey.IsGuest(workspaceKey))
        {
            return false;
        }

        if (!_revokedGuestKeys.TryGetValue(workspaceKey, out var expiresUtc))
        {
            return false;
        }

        if (expiresUtc > _timeProvider.GetUtcNow())
        {
            return true;
        }

        _revokedGuestKeys.TryRemove(workspaceKey, out _);
        return false;
    }

    public string? ResolveFilePath(string workspaceKey, string fileName)
    {
        if (!WorkspaceKey.IsValid(workspaceKey)
            || string.IsNullOrWhiteSpace(fileName)
            || fileName != Path.GetFileName(fileName)
            || fileName.Contains('/')
            || fileName.Contains('\\')
            || fileName.Contains('\0'))
        {
            return null;
        }

        var workspaceRoot = Path.Combine(_baseRootPath, workspaceKey);
        var fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, fileName));
        if (!WorkspacePathGuard.IsWithinRoot(workspaceRoot, fullPath) || !File.Exists(fullPath))
        {
            return null;
        }

        if (_workspaces.TryGetValue(workspaceKey, out var workspace))
        {
            workspace.MarkActive();
        }

        return fullPath;
    }

    private sealed class AdoptionProgress
    {
        public Dictionary<string, long> QuotaDrops { get; } = new(PathComparer);
        public Dictionary<int, int> ImportedIds { get; } = [];
        public Dictionary<int, int> PendingParents { get; } = [];
        public HashSet<Guid> DroppedSources { get; } = [];

        public void DropForQuota(AudioFile track, long bytes)
        {
            QuotaDrops[track.FileName] = bytes;
            if (track.Edits.IsEmpty)
            {
                DroppedSources.Add(track.SourceId);
            }
        }
    }

    private enum AdoptionAttemptStatus
    {
        Completed,
        AlreadyInProgress,
        PartialFailure,
        RetryLater
    }

    internal TimeSpan AdoptionMaxWait =>
        2 * (_limits.DownloadTimeout > _limits.ProcessingTimeout ? _limits.DownloadTimeout : _limits.ProcessingTimeout);

    internal Task? GetPendingAdoptionTask(string guestKey) =>
        _pendingAdoptions.TryGetValue(guestKey, out var task) ? task : null;

    public Task<GuestAdoptionResult> MoveGuestWorkspaceToUserAsync(
        string guestWorkspaceKey,
        string userWorkspaceKey,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKey.IsValid(guestWorkspaceKey) || !WorkspaceKey.IsGuest(guestWorkspaceKey))
        {
            return Task.FromResult(GuestAdoptionResult.Nothing);
        }

        if (!WorkspaceKey.IsValid(userWorkspaceKey) || !WorkspaceKey.IsUser(userWorkspaceKey))
        {
            throw new ArgumentException("Invalid user workspace key.", nameof(userWorkspaceKey));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // If another sign-in already claimed deferred adoption for this guest, do not steal
            // the guest during the poll interval or set a competing Deferred banner.
            if (_pendingAdoptions.ContainsKey(guestWorkspaceKey))
            {
                return new GuestAdoptionResult(GuestAdoptionStatus.Deferred);
            }

            var progress = new AdoptionProgress();
            var (attemptStatus, immediate) = TryAdoptNow(guestWorkspaceKey, userWorkspaceKey, progress, force: false);
            if (attemptStatus == AdoptionAttemptStatus.Completed)
            {
                var completed = immediate!;
                ApplyAdoptionNotice(userWorkspaceKey, completed);
                return completed;
            }

            var deferred = new GuestAdoptionResult(GuestAdoptionStatus.Deferred);
            if (attemptStatus == AdoptionAttemptStatus.AlreadyInProgress)
            {
                return deferred;
            }

            // Claim the pending slot and publish the Deferred notice BEFORE starting the
            // polling loop so deferred completion always observes Deferred and a second
            // racing account cannot get a stuck Deferred banner.
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_pendingAdoptions.TryAdd(guestWorkspaceKey, completion.Task))
            {
                try
                {
                    ApplyAdoptionNotice(userWorkspaceKey, deferred);
                    _ = RunDeferredAdoptionAsync(guestWorkspaceKey, userWorkspaceKey, completion, progress, attemptStatus);
                }
                catch
                {
                    _pendingAdoptions.TryRemove(guestWorkspaceKey, out _);
                    completion.TrySetResult();
                    throw;
                }
            }

            return deferred;
        }, CancellationToken.None);
    }

    private (AdoptionAttemptStatus Status, GuestAdoptionResult? Result) TryAdoptNow(
        string guestKey,
        string userKey,
        AdoptionProgress progress,
        bool force,
        bool acceptFailures = false)
    {
        if (!_adoptionsInProgress.TryAdd(guestKey, 0))
        {
            return (AdoptionAttemptStatus.AlreadyInProgress, null);
        }

        try
        {
            var guestRootPath = Path.Combine(_baseRootPath, guestKey);
            UserWorkspace? guestWorkspace;
            IReadOnlyList<AudioFile> guestSnapshot = [];
            string? tombstone = null;

            // Keep key lock scope strictly O(1): seal guest, verify idle state, snapshot library,
            // and rename directory to a tracked tombstone. Close/revoke happens only after migration succeeds.
            var guestLock = GetKeyLock(guestKey);
            lock (guestLock)
            {
                var hasWorkspace = _workspaces.TryGetValue(guestKey, out guestWorkspace);
                var hasPreservedTombstone = _preservedFailedTombstones.TryGetValue(guestKey, out var existingTombstone);
                var dirExists = Directory.Exists(guestRootPath);

                if (!hasWorkspace && !dirExists && !hasPreservedTombstone)
                {
                    return (AdoptionAttemptStatus.Completed, GuestAdoptionResult.Nothing);
                }

                if (guestWorkspace is not null)
                {
                    guestWorkspace.SealForAdoption();
                    if (!force && guestWorkspace.HasWorkInFlight)
                    {
                        return (AdoptionAttemptStatus.RetryLater, null);
                    }

                    guestSnapshot = guestWorkspace.Library.Snapshot();
                }

                if (hasPreservedTombstone && existingTombstone is not null)
                {
                    // Reuse a tombstone left behind by a failed rollback rather than reporting
                    // false completion with zero files.
                    tombstone = existingTombstone;
                }
                else if (dirExists)
                {
                    // Track the tombstone path BEFORE Directory.Move so concurrent orphan cleanup
                    // can never see an untracked tombstone and delete it mid-migration.
                    tombstone = TryMoveToActiveMigrationTombstone(guestRootPath);
                    if (tombstone is null)
                    {
                        return (AdoptionAttemptStatus.RetryLater, null);
                    }
                }
            }

            var userTracksToImport = guestSnapshot
                .Where(static t => t.Kind != AudioFileKind.Converted)
                .ToList();

            var movedTrackIds = new List<int>();
            GuestAdoptionResult migrationResult;

            try
            {
                if (userTracksToImport.Count > 0)
                {
                    var userWorkspace = (UserWorkspace)GetOrCreate(userKey);
                    userWorkspace.MarkActive();

                    migrationResult = MoveGuestContentsIntoUserWorkspace(
                        userTracksToImport,
                        tombstone,
                        userWorkspace,
                        movedTrackIds,
                        progress);
                    userWorkspace.NotifyStorageChanged();
                }
                else
                {
                    migrationResult = guestWorkspace is not null
                        ? new GuestAdoptionResult(GuestAdoptionStatus.Completed)
                        : GuestAdoptionResult.Nothing;
                }
            }
            catch (Exception ex)
            {
                CoreDiagnostics.Warn(
                    $"Guest workspace adoption failed ({LogRedaction.Summarize(guestKey)} -> {LogRedaction.Summarize(userKey)}): {ex.GetType().Name}");
                RestoreFailedAdoption(guestKey, guestRootPath, guestWorkspace, tombstone, movedTrackIds);
                return (AdoptionAttemptStatus.RetryLater, null);
            }

            if (migrationResult.FilesFailed > 0 && !acceptFailures)
            {
                RestoreFailedAdoption(guestKey, guestRootPath, guestWorkspace, tombstone, movedTrackIds);
                return (AdoptionAttemptStatus.PartialFailure, null);
            }

            lock (guestLock)
            {
                _workspaces.TryRemove(guestKey, out var removed);
                _revokedGuestKeys[guestKey] = _timeProvider.GetUtcNow().Add(_guestRevocationTtl);
                (removed ?? guestWorkspace)?.Close(WorkspaceCloseReason.Moved);
            }

            if (tombstone is not null)
            {
                try
                {
                    TryDeleteDirectory(tombstone);
                }
                finally
                {
                    _preservedFailedTombstones.TryRemove(guestKey, out _);
                    _activeMigrationTombstones.TryRemove(Path.GetFullPath(tombstone), out _);
                }
            }

            var notifyMoved = guestWorkspace is not null ? guestWorkspace.NotifyMoved : (Action?)null;
            return (AdoptionAttemptStatus.Completed, migrationResult with { NotifyMovedCallback = notifyMoved });
        }
        finally
        {
            _adoptionsInProgress.TryRemove(guestKey, out _);
        }
    }

    private async Task RunDeferredAdoptionAsync(
        string guestKey,
        string userKey,
        TaskCompletionSource completion,
        AdoptionProgress progress,
        AdoptionAttemptStatus initialStatus)
    {
        try
        {
            var deadline = _timeProvider.GetUtcNow() + AdoptionMaxWait;
            var forcedAttempts = 0;
            var partialFailures = initialStatus == AdoptionAttemptStatus.PartialFailure ? 1 : 0;

            while (true)
            {
                await Task.Delay(AdoptionPollInterval, _timeProvider).ConfigureAwait(false);

                var force = _timeProvider.GetUtcNow() >= deadline;
                var (attemptStatus, result) = await Task.Run(() => TryAdoptNow(
                    guestKey, userKey, progress, force, acceptFailures: partialFailures >= MaxPartialFailureRetries))
                    .ConfigureAwait(false);
                if (attemptStatus == AdoptionAttemptStatus.Completed)
                {
                    var completed = result!;
                    ApplyAdoptionNotice(userKey, completed);
                    // Auth cookie was already written during sign-in; notify remaining guest tabs now.
                    completed.NotifyMoved();
                    return;
                }

                partialFailures = attemptStatus == AdoptionAttemptStatus.PartialFailure ? partialFailures + 1 : 0;
                if (force && ++forcedAttempts >= ForcedAdoptionAttempts)
                {
                    GiveUpAdoption(guestKey, userKey, $"after {ForcedAdoptionAttempts} forced attempts");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            CoreDiagnostics.Warn(
                $"Deferred guest adoption crashed ({LogRedaction.Summarize(guestKey)} -> {LogRedaction.Summarize(userKey)}): {ex.GetType().Name}");
            try
            {
                GiveUpAdoption(guestKey, userKey, "after an unexpected error");
            }
            catch (Exception giveUpEx)
            {
                CoreDiagnostics.Warn(
                    $"Failed to clean up after deferred adoption crash ({LogRedaction.Summarize(guestKey)}): {giveUpEx.GetType().Name}");
            }
        }
        finally
        {
            _pendingAdoptions.TryRemove(guestKey, out _);
            completion.TrySetResult();
        }
    }

    private void RestoreFailedAdoption(
        string guestKey,
        string guestRootPath,
        UserWorkspace? guestWorkspace,
        string? tombstone,
        List<int> movedTrackIds)
    {
        if (tombstone is not null)
        {
            var fullTombstone = Path.GetFullPath(tombstone);
            var guestLock = GetKeyLock(guestKey);
            lock (guestLock)
            {
                TryRestoreTombstoneDirectory(tombstone, guestRootPath, guestKey, context: null);

                // Keep the tombstone tracked by guestKey if rollback rename failed so orphan cleanup
                // cannot delete unmigrated files and the next retry can pick it up in O(1).
                if (!Directory.Exists(tombstone))
                {
                    _preservedFailedTombstones.TryRemove(guestKey, out _);
                    _activeMigrationTombstones.TryRemove(fullTombstone, out _);
                }
                else
                {
                    _preservedFailedTombstones[guestKey] = fullTombstone;
                }
            }
        }

        if (guestWorkspace is not null && movedTrackIds.Count > 0)
        {
            foreach (var trackId in movedTrackIds)
            {
                guestWorkspace.Library.RemoveStale(trackId);
            }
        }
    }

    private void GiveUpAdoption(string guestKey, string userKey, string reason)
    {
        var guestRootPath = Path.Combine(_baseRootPath, guestKey);
        var guestLock = GetKeyLock(guestKey);
        lock (guestLock)
        {
            if (_workspaces.TryGetValue(guestKey, out var guest))
            {
                guest.UnsealAfterFailedAdoption();
            }

            if (_preservedFailedTombstones.TryRemove(guestKey, out var strandedTombstone))
            {
                TryRestoreTombstoneDirectory(strandedTombstone, guestRootPath, guestKey, context: "on give-up");

                // Always release tracking on give-up so orphan cleanup can reclaim disk space if restore failed.
                _activeMigrationTombstones.TryRemove(strandedTombstone, out _);
            }
        }

        ApplyAdoptionNotice(userKey, new GuestAdoptionResult(GuestAdoptionStatus.Failed));
        CoreDiagnostics.Warn(
            $"Gave up adopting guest workspace ({LogRedaction.Summarize(guestKey)} -> {LogRedaction.Summarize(userKey)}) {reason}.");
    }

    private static void TryRestoreTombstoneDirectory(
        string tombstonePath,
        string guestRootPath,
        string guestKey,
        string? context)
    {
        if (!Directory.Exists(tombstonePath) || Directory.Exists(guestRootPath))
        {
            return;
        }

        try
        {
            Directory.Move(tombstonePath, guestRootPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            var suffix = string.IsNullOrEmpty(context) ? string.Empty : $" {context}";
            CoreDiagnostics.Warn(
                $"Could not restore guest workspace directory{suffix} ({LogRedaction.Summarize(guestKey)}): " +
                LogRedaction.DescribeException(ex, tombstonePath, guestRootPath));
        }
    }

    private void ApplyAdoptionNotice(string userWorkspaceKey, GuestAdoptionResult result)
    {
        if (result.RequiresAttention)
        {
            var userWorkspace = (UserWorkspace)GetOrCreate(userWorkspaceKey);
            userWorkspace.ApplyAdoptionNotice(result);
            return;
        }

        if (_workspaces.TryGetValue(userWorkspaceKey, out var existingUserWorkspace))
        {
            existingUserWorkspace.ApplyAdoptionNotice(result);
        }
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
            var tombstonesToDelete = new List<string>();

            foreach (var key in _workspaces.Keys.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var keyLock = GetKeyLock(key);
                UserWorkspace? closed = null;
                lock (keyLock)
                {
                    if (!_workspaces.TryGetValue(key, out var workspace))
                    {
                        continue;
                    }

                    // Never evict a workspace with an in-flight job or active write reservation (CORE-07).
                    if (IsBusyForEviction(workspace))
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
                        removed.Close(WorkspaceCloseReason.Expired);
                        closed = removed;
                        var tombstone = TryMoveToTombstone(removed.RootPath);
                        if (tombstone is not null)
                        {
                            tombstonesToDelete.Add(tombstone);
                        }

                        removedCount++;
                    }
                }
                closed?.NotifyClosed();
            }

            foreach (var tombstone in tombstonesToDelete)
            {
                TryDeleteDirectory(tombstone);
            }

            foreach (var (revokedKey, expiresUtc) in _revokedGuestKeys)
            {
                if (expiresUtc <= now)
                {
                    _revokedGuestKeys.TryRemove(revokedKey, out _);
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
            var tombstonesToDelete = new List<(string Path, bool CountAsOrphan)>();

            foreach (var directory in new DirectoryInfo(_baseRootPath).EnumerateDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var name = directory.Name;
                if (IsTombstoneDirectoryName(name))
                {
                    if (!_activeMigrationTombstones.ContainsKey(Path.GetFullPath(directory.FullName)))
                    {
                        tombstonesToDelete.Add((directory.FullName, CountAsOrphan: false));
                    }

                    continue;
                }

                if (!WorkspaceKey.IsValid(name) || _workspaces.ContainsKey(name))
                {
                    continue;
                }

                // Walk directory timestamps outside any key lock (CORE-06).
                if (GetLastActivityUtc(directory) > cutoffUtc)
                {
                    continue;
                }

                string? detachedPath = null;
                var keyLock = GetKeyLock(name);
                lock (keyLock)
                {
                    if (_workspaces.ContainsKey(name) || !Directory.Exists(directory.FullName))
                    {
                        continue;
                    }

                    detachedPath = TryMoveToTombstone(directory.FullName);
                }

                if (detachedPath is not null)
                {
                    tombstonesToDelete.Add((detachedPath, CountAsOrphan: true));
                }
            }

            foreach (var (path, countAsOrphan) in tombstonesToDelete)
            {
                if (TryDeleteDirectory(path) && countAsOrphan)
                {
                    deletedCount++;
                }
            }

            return deletedCount;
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
                    workspace.Close(WorkspaceCloseReason.Shutdown);
                }
            }
        }
    }

    private static bool IsBusyForEviction(UserWorkspace workspace) =>
        workspace.HasWorkInFlight || workspace.ReservedBytes > 0 || workspace.IsSealedForAdoption;

    private UserWorkspace CreateWorkspace(string workspaceKey, string rootPath, string? ownerClientIp)
    {
        var isGuest = WorkspaceKey.IsGuest(workspaceKey);
        return new UserWorkspace(
            workspaceKey,
            rootPath,
            _youtubeDownloader,
            _jobScheduler,
            _timeProvider,
            _limits,
            ensureGlobalCapacity: (additionalBytes, alreadyReserved) =>
                EnsureGlobalCapacity(workspaceKey, additionalBytes, isGuest, alreadyReserved),
            ownerClientIp: ownerClientIp);
    }

    private void EnsureGuestWorkspaceCapacityLocked(string incomingWorkspaceKey, string clientIp)
    {
        EnsureBucket(w => w.OwnerClientIp == clientIp, _limits.MaxGuestWorkspacesPerIp);
        if (ClientNetwork.FromNormalizedIp(clientIp) is { } network)
        {
            EnsureBucket(w => w.OwnerClientNetwork == network, _limits.MaxGuestWorkspacesPerNetwork);
        }
        EnsureBucket(static _ => true, _limits.MaxLiveGuestWorkspaces);

        void EnsureBucket(Func<UserWorkspace, bool> inBucket, int max)
        {
            int CountGuests() => _workspaces.Values.Count(w => w.IsGuest && inBucket(w));
            var needed = CountGuests() - max + 1;
            if (needed <= 0)
            {
                return;
            }

            foreach (var candidate in EvictionCandidates(incomingWorkspaceKey, CapacityScope.Guests, inBucket))
            {
                if (TryEvictWorkspace(candidate, allowUsers: false, out _) && --needed == 0)
                {
                    break;
                }
            }

            if (CountGuests() >= max)
            {
                throw UserFacingException.TooManyGuestWorkspaces();
            }
        }
    }

    private enum EvictionTier { IdleGuest, SilentTabGuest, ExpiredGuest, IdleUser }
    private enum CapacityScope { All, Guests, Users }

    private static bool InScope(UserWorkspace workspace, CapacityScope scope) =>
        scope == CapacityScope.All || workspace.IsGuest == (scope == CapacityScope.Guests);

    private EvictionTier? GetEvictionTier(UserWorkspace workspace, DateTimeOffset now, bool allowUsers)
    {
        if (IsBusyForEviction(workspace))
        {
            return null;
        }
        if (!workspace.IsGuest)
        {
            return allowUsers && workspace.ActiveTabs <= 0 ? EvictionTier.IdleUser : null;
        }
        if (workspace.ActiveTabs <= 0)
        {
            return EvictionTier.IdleGuest;
        }
        if (now - workspace.LastAccessedUtc >= _limits.GuestTabIdle)
        {
            return EvictionTier.SilentTabGuest;
        }
        return now - workspace.CreatedUtc >= _limits.GuestMaxLifetime ? EvictionTier.ExpiredGuest : null;
    }

    private IEnumerable<UserWorkspace> EvictionCandidates(
        string excludeKey, CapacityScope scope, Func<UserWorkspace, bool>? inBucket = null)
    {
        var now = _timeProvider.GetUtcNow();
        return _workspaces.Values
            .Where(w => w.WorkspaceKey != excludeKey && InScope(w, scope) && (inBucket is null || inBucket(w)))
            .Select(w => (Workspace: w, Tier: GetEvictionTier(w, now, scope != CapacityScope.Guests)))
            .Where(c => c.Tier.HasValue)
            .OrderBy(c => c.Tier)
            .ThenBy(c => c.Workspace.LastAccessedUtc)
            .ThenBy(c => c.Workspace.CreatedUtc)
            .Select(c => c.Workspace);
    }

    private bool TryEvictWorkspace(UserWorkspace candidate, bool allowUsers, out long freedBytes)
    {
        freedBytes = 0;
        var key = candidate.WorkspaceKey;
        string? tombstone;
        lock (GetKeyLock(key))
        {
            if (!_workspaces.TryGetValue(key, out var workspace) || workspace != candidate
                || GetEvictionTier(workspace, _timeProvider.GetUtcNow(), allowUsers) is null
                || !_workspaces.TryRemove(key, out _))
            {
                return false;
            }

            workspace.Close(WorkspaceCloseReason.Evicted);
            tombstone = TryMoveToTombstone(workspace.RootPath);
        }

        candidate.NotifyClosed();
        if (tombstone is not null)
        {
            freedBytes = StorageFileHelper.GetDirectorySizeBytes(tombstone);
            TryDeleteDirectory(tombstone);
        }
        return true;
    }

    private long GetDiskUsageBytes(Func<string, bool> keyFilter)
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
                if (WorkspaceKey.IsValid(directory.Name) && keyFilter(directory.Name))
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

    private void EnsureGlobalCapacity(
        string requestingWorkspaceKey,
        long additionalBytes,
        bool isGuest,
        bool alreadyReservedLocally)
    {
        var uncountedIncoming = alreadyReservedLocally ? 0 : Math.Max(0, additionalBytes);
        EnsureCapacityBudget(requestingWorkspaceKey, uncountedIncoming,
            isGuest ? _limits.MaxGuestStorageBytes : _limits.MaxUserStorageBytes,
            isGuest ? CapacityScope.Guests : CapacityScope.Users);
        EnsureCapacityBudget(requestingWorkspaceKey, uncountedIncoming, _limits.MaxGlobalStorageBytes, CapacityScope.All);
    }

    private void EnsureCapacityBudget(
        string requestingWorkspaceKey,
        long uncountedIncoming,
        long maxBytes,
        CapacityScope scope)
    {
        // Reclamation cannot make room for a request larger than the entire budget.
        if (uncountedIncoming > maxBytes || (_workspaces.TryGetValue(requestingWorkspaceKey, out var requester)
            && requester.ReservedBytes + (scope == CapacityScope.Users ? requester.IncomingTransfers : 0)
                > maxBytes - uncountedIncoming))
        {
            throw UserFacingException.GlobalStorageFull();
        }

        // Fast O(workspaces) in-memory check avoids walking the filesystem on the hot path
        // while accounting for in-flight space reservations across concurrent uploads.
        long cachedTotal = 0;
        foreach (var workspace in _workspaces.Values)
        {
            if (!InScope(workspace, scope))
            {
                continue;
            }

            cachedTotal += Math.Max(0, workspace.CachedCommittedBytes) + (scope == CapacityScope.Users ? workspace.IncomingTransfers : 0);
        }

        if (cachedTotal + uncountedIncoming <= maxBytes)
        {
            return;
        }

        // Only verify from disk and reclaim unreferenced files / evict eligible workspaces when approaching the cap.
        // Called strictly outside any workspace _quotaLock, so _globalCapacityLock cannot deadlock.
        lock (_globalCapacityLock)
        {
            var committed = GetAuthoritativeCommittedBytes(scope);
            if (committed + uncountedIncoming <= maxBytes)
            {
                return;
            }

            var needed = committed + uncountedIncoming - maxBytes;
            long reclaimed = 0;

            var cleanupTargets = _workspaces.Values.Where(w => InScope(w, scope)).OrderByDescending(w => w.IsGuest);

            foreach (var workspace in cleanupTargets)
            {
                if (reclaimed >= needed)
                {
                    break;
                }

                var cleaned = workspace.DeleteUnusedFiles(minAge: TimeSpan.Zero, bytesToFree: needed - reclaimed);
                reclaimed += cleaned.BytesFreed;
            }

            committed = GetAuthoritativeCommittedBytes(scope);
            if (committed + uncountedIncoming <= maxBytes)
            {
                return;
            }

            // Only evict workspaces whose removal can relieve this particular budget.
            needed = committed + uncountedIncoming - maxBytes;
            var candidates = EvictionCandidates(requestingWorkspaceKey, scope)
                .Where(w => w.GetUsedBytes() > 0)
                .ToArray();
            // Preserve idle libraries when even evicting every eligible workspace cannot free enough.
            if (candidates.Sum(w => w.CachedUsedBytes) < needed)
            {
                throw UserFacingException.GlobalStorageFull();
            }

            foreach (var candidate in candidates)
            {
                if (TryEvictWorkspace(candidate, scope != CapacityScope.Guests, out var freed))
                {
                    needed -= freed;
                    if (needed <= 0)
                    {
                        break;
                    }
                }
            }

            committed = GetAuthoritativeCommittedBytes(scope);
            if (committed + uncountedIncoming > maxBytes)
            {
                throw UserFacingException.GlobalStorageFull();
            }
        }
    }

    private long GetAuthoritativeCommittedBytes(CapacityScope scope)
    {
        var diskBytes = scope switch
        {
            CapacityScope.Guests => GetDiskUsageBytes(WorkspaceKey.IsGuest),
            CapacityScope.Users => GetDiskUsageBytes(WorkspaceKey.IsUser),
            _ => StorageFileHelper.GetDirectorySizeBytes(_baseRootPath)
        };

        long reservedBytes = 0;
        foreach (var workspace in _workspaces.Values)
        {
            if (!InScope(workspace, scope))
            {
                continue;
            }

            reservedBytes += Math.Max(0, workspace.ReservedBytes) + (scope == CapacityScope.Users ? workspace.IncomingTransfers : 0);
        }

        return diskBytes + reservedBytes;
    }

    private Lock GetKeyLock(string workspaceKey) =>
        _keyLocks[GetKeyLockIndex(workspaceKey)];

    private static int GetKeyLockIndex(string workspaceKey) =>
        (int)((uint)StringComparer.Ordinal.GetHashCode(workspaceKey) % KeyLockStripeCount);

    // A version inherits the priority of its own timestamp, but its original must
    // be admitted first. Other branches still compete by recency, one file at a time.
    private static IEnumerable<FileInfo> OrderForAdoption(
        string root, IReadOnlyDictionary<string, AudioFile> tracks)
    {
        var files = new DirectoryInfo(root).EnumerateFiles()
            .Where(f => tracks.ContainsKey(f.Name))
            .OrderByDescending(static f => f.LastWriteTimeUtc)
            .ThenByDescending(f => tracks[f.Name].Id)
            .ThenBy(static f => f.Name, StringComparer.Ordinal)
            .ToList();
        var originals = files.Where(f => tracks[f.Name].Edits.IsEmpty)
            .ToDictionary(f => tracks[f.Name].SourceId);

        foreach (var file in files)
        {
            var track = tracks[file.Name];
            if (originals.Remove(track.SourceId, out var original))
            {
                yield return original;
            }

            if (!track.Edits.IsEmpty)
            {
                yield return file;
            }
        }
    }

    // A previous attempt can have moved the original but failed on a child.
    // Pin that original until the remaining versions are registered.
    private static HashSet<Guid> PinPreviouslyMovedSources(
        UserWorkspace userWorkspace, IReadOnlyList<AudioFile> pending, List<WriteReservation> reservations)
    {
        var needed = pending.Where(t => !t.Edits.IsEmpty).Select(t => t.SourceId).ToHashSet();
        var available = new HashSet<Guid>();
        foreach (var source in userWorkspace.Library.GetTracks())
        {
            if (!source.Edits.IsEmpty || !needed.Contains(source.SourceId))
            {
                continue;
            }

            reservations.Add(userWorkspace.ReserveWrite(0, source.FullPath));
            if (userWorkspace.Library.TryGetById(source.Id) is not null && File.Exists(source.FullPath)
                && (source.RetainedSourcePath is not { } native || File.Exists(native)))
            {
                available.Add(source.SourceId);
            }
        }

        return available;
    }

    private GuestAdoptionResult MoveGuestContentsIntoUserWorkspace(
        IReadOnlyList<AudioFile> userTracksToImport,
        string? migrationSourceRoot,
        UserWorkspace userWorkspace,
        List<int> movedTrackIds,
        AdoptionProgress progress)
    {
        Directory.CreateDirectory(userWorkspace.RootPath);

        var tracksByFileName = new Dictionary<string, AudioFile>(PathComparer);
        foreach (var track in userTracksToImport)
        {
            if (!string.IsNullOrWhiteSpace(track.FileName))
            {
                tracksByFileName[track.FileName] = track;
            }
        }

        var remainingQuotaBytes = Math.Max(
            0,
            userWorkspace.QuotaBytes - userWorkspace.GetUsedBytes() - userWorkspace.ReservedBytes);
        var movedMap = new Dictionary<string, (string NewFileName, string NewFullPath)>(PathComparer);
        var destinationReservations = new List<WriteReservation>();
        var filesMoved = 0;
        var filesFailed = 0;

        try
        {
            if (migrationSourceRoot is not null && Directory.Exists(migrationSourceRoot))
            {
                var availableSources = progress.ImportedIds.Count == 0
                    ? new HashSet<Guid>()
                    : PinPreviouslyMovedSources(userWorkspace, userTracksToImport, destinationReservations);

                foreach (var fileInfo in OrderForAdoption(migrationSourceRoot, tracksByFileName))
                {
                    var track = tracksByFileName[fileInfo.Name];
                    var sourcePath = fileInfo.FullName;
                    if (progress.QuotaDrops.ContainsKey(fileInfo.Name))
                    {
                        continue;
                    }

                    var baseName = Path.GetFileNameWithoutExtension(sourcePath);
                    var extension = Path.GetExtension(sourcePath);
                    if (string.IsNullOrWhiteSpace(baseName))
                    {
                        continue;
                    }

                    var retained = track.RetainedSourceInfo is null
                        ? null
                        : Path.ChangeExtension(sourcePath, AudioFile.RetainedSourceExtension);
                    long fileLength;
                    try
                    {
                        fileLength = fileInfo.Length + (retained is null ? 0 : new FileInfo(retained).Length);
                    }
                    catch (IOException)
                    {
                        filesFailed++;
                        continue;
                    }

                    if (fileLength > remainingQuotaBytes || progress.DroppedSources.Contains(track.SourceId))
                    {
                        // Leave quota-dropped files untouched in the tombstone so a mid-adoption
                        // failure never destroys source files before retry; tombstone deletion cleans
                        // them up once adoption succeeds.
                        progress.DropForQuota(track, fileLength);
                        continue;
                    }

                    if (!track.Edits.IsEmpty && !availableSources.Contains(track.SourceId))
                    {
                        // A failed source move must defer its descendants to the same retry.
                        remainingQuotaBytes -= fileLength;
                        filesFailed++;
                        continue;
                    }

                    var (uniqueBaseName, destReservation) = userWorkspace.ReserveUniqueFileName(
                        baseName, retained is null ? [extension] : [extension, AudioFile.RetainedSourceExtension]);
                    // Track destination reservation immediately so it can never leak; keep it alive
                    // until ImportTracks finishes (CORE-05).
                    destinationReservations.Add(destReservation);
                    var destinationPath = Path.Combine(userWorkspace.RootPath, uniqueBaseName + extension);

                    try
                    {
                        // Keep the newest file's place in the quota even if its move needs a retry.
                        remainingQuotaBytes -= fileLength;
                        using var transfer = userWorkspace.ReserveTransfer(fileLength);
                        EnsureCapacityBudget(userWorkspace.WorkspaceKey, 0, _limits.MaxUserStorageBytes, CapacityScope.Users);
                        if (retained is null)
                        {
                            MoveOrCopyFile(sourcePath, destinationPath);
                        }
                        else
                        {
                            MovePlaybackPair(sourcePath, destinationPath, retained);
                        }

                        if (track.Edits.IsEmpty)
                        {
                            availableSources.Add(track.SourceId);
                        }

                        movedMap[fileInfo.Name] = (uniqueBaseName, destinationPath);
                        filesMoved++;
                    }
                    catch (UserFacingException)
                    {
                        progress.DropForQuota(track, fileLength);
                        remainingQuotaBytes += fileLength;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        if (retained is null)
                        {
                            StorageFileHelper.TryDeleteFile(destinationPath);
                        }

                        destinationReservations.Remove(destReservation);
                        destReservation.Dispose();
                        filesFailed++;
                        CoreDiagnostics.Warn(
                            $"Could not move guest file ({LogRedaction.Summarize(fileInfo.Name)}) to user workspace: " +
                            LogRedaction.DescribeException(ex, sourcePath, destinationPath));
                    }
                }
            }

            return new GuestAdoptionResult(
                GuestAdoptionStatus.Completed,
                progress.ImportedIds.Count + filesMoved,
                progress.QuotaDrops.Count,
                progress.QuotaDrops.Values.Sum(),
                filesFailed);
        }
        finally
        {
            try
            {
                if (movedMap.Count > 0)
                {
                    var imported = new List<AudioFile>(movedMap.Count);
                    foreach (var sourceFile in userTracksToImport)
                    {
                        if (string.IsNullOrWhiteSpace(sourceFile.FileName)
                            || !movedMap.TryGetValue(sourceFile.FileName, out var moved))
                        {
                            continue;
                        }

                        var migrated = sourceFile with
                        {
                            DirectoryPath = userWorkspace.RootPath,
                            FileNameWithoutExtension = moved.NewFileName
                        };

                        if (!File.Exists(migrated.FullPath))
                        {
                            continue;
                        }

                        imported.Add(migrated);
                        movedTrackIds.Add(sourceFile.Id);
                    }

                    if (imported.Count > 0)
                    {
                        var added = userWorkspace.AudioService.ImportTracks(imported);
                        foreach (var (original, current) in imported.Zip(added))
                        {
                            progress.ImportedIds[original.Id] = current.Id;
                            if (original.ParentId is { } parent && current.ParentId is null)
                            {
                                progress.PendingParents[current.Id] = parent;
                            }
                        }
                        userWorkspace.Library.ResolveImportedParents(progress.PendingParents, progress.ImportedIds);
                    }
                }
            }
            finally
            {
                foreach (var reservation in destinationReservations)
                {
                    reservation.Dispose();
                }
            }
        }
    }

    private string? TryMoveToActiveMigrationTombstone(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return null;
        }

        var tombstone = $"{directoryPath}{TombstoneMarker}{Guid.NewGuid():N}";
        var fullTombstone = Path.GetFullPath(tombstone);
        _activeMigrationTombstones[fullTombstone] = 0;

        try
        {
            Directory.Move(directoryPath, tombstone);
            return tombstone;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            _activeMigrationTombstones.TryRemove(fullTombstone, out _);
            CoreDiagnostics.Warn(
                $"Could not detach workspace directory ({LogRedaction.Summarize(Path.GetFileName(directoryPath))}) via rename: " +
                LogRedaction.DescribeException(ex, tombstone, directoryPath));
            return null;
        }
    }

    private static string? TryMoveToTombstone(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return null;
        }

        var tombstone = $"{directoryPath}{TombstoneMarker}{Guid.NewGuid():N}";
        try
        {
            Directory.Move(directoryPath, tombstone);
            return tombstone;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            CoreDiagnostics.Warn(
                $"Could not detach workspace directory ({LogRedaction.Summarize(Path.GetFileName(directoryPath))}) via rename: " +
                LogRedaction.DescribeException(ex, tombstone, directoryPath));
            return null;
        }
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

    // Both workspace directories share the storage volume. ReserveTransfer covers
    // ownership changes only, so never duplicate the native file during migration.
    internal static void MovePlaybackPair(string playback, string destination, string retained)
    {
        var nativeDestination = Path.ChangeExtension(destination, AudioFile.RetainedSourceExtension);
        File.Move(retained, nativeDestination);
        try
        {
            File.Move(playback, destination);
        }
        catch
        {
            File.Move(nativeDestination, retained);
            throw;
        }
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
        var deleted = StorageFileHelper.TryDeleteDirectory(path);
        if (!deleted && Directory.Exists(path))
        {
            CoreDiagnostics.Warn($"Could not delete workspace directory ({LogRedaction.Summarize(Path.GetFileName(path))}).");
        }

        return deleted;
    }
}
