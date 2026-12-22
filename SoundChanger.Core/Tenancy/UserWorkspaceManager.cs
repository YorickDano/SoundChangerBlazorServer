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
    private const int ForcedAdoptionAttempts = 30;
    private static readonly TimeSpan AdoptionPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultGuestRevocationTtl = TimeSpan.FromDays(7);
    public const string UnknownClientIpKey = "unknown";

    private readonly string _baseRootPath;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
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
        AudioLimitsOptions? limits = null)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(storageOptions.RootPath);

        _baseRootPath = Path.GetFullPath(storageOptions.RootPath);
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _limits = limits ?? new AudioLimitsOptions();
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

        // Collapse missing/whitespace IPs into one shared bucket matching GuestCircuitLimiter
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

    private enum AdoptionAttemptStatus
    {
        Completed,
        AlreadyInProgress,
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
            throw new ArgumentException($"Invalid user workspace key '{userWorkspaceKey}'.", nameof(userWorkspaceKey));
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

            var (attemptStatus, immediate) = TryAdoptNow(guestWorkspaceKey, userWorkspaceKey, force: false);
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
                    _ = RunDeferredAdoptionAsync(guestWorkspaceKey, userWorkspaceKey, completion);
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
        bool force)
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
                        movedTrackIds);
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
                    $"Guest workspace adoption failed ({LogRedaction.Summarize(guestKey)} -> {LogRedaction.Summarize(userKey)}): {ex.Message}",
                    ex);
                RestoreFailedAdoption(guestKey, guestRootPath, guestWorkspace, tombstone, movedTrackIds);
                return (AdoptionAttemptStatus.RetryLater, null);
            }

            lock (guestLock)
            {
                _workspaces.TryRemove(guestKey, out var removed);
                _revokedGuestKeys[guestKey] = _timeProvider.GetUtcNow().Add(GetGuestRevocationTtl());
                (removed ?? guestWorkspace)?.Close();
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
        TaskCompletionSource completion)
    {
        try
        {
            var deadline = _timeProvider.GetUtcNow() + AdoptionMaxWait;
            var forcedAttempts = 0;

            while (true)
            {
                await Task.Delay(AdoptionPollInterval, _timeProvider).ConfigureAwait(false);

                var force = _timeProvider.GetUtcNow() >= deadline;
                var (attemptStatus, result) = await Task.Run(() => TryAdoptNow(guestKey, userKey, force))
                    .ConfigureAwait(false);
                if (attemptStatus == AdoptionAttemptStatus.Completed)
                {
                    var completed = result!;
                    ApplyAdoptionNotice(userKey, completed);
                    // Auth cookie was already written during sign-in; notify remaining guest tabs now.
                    completed.NotifyMoved();
                    return;
                }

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
                $"Deferred guest adoption crashed ({LogRedaction.Summarize(guestKey)} -> {LogRedaction.Summarize(userKey)}): {ex.Message}",
                ex);
            try
            {
                GiveUpAdoption(guestKey, userKey, "after an unexpected error");
            }
            catch (Exception giveUpEx)
            {
                CoreDiagnostics.Warn(
                    $"Failed to clean up after deferred adoption crash ({LogRedaction.Summarize(guestKey)}): {giveUpEx.Message}",
                    giveUpEx);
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
                $"Could not restore guest workspace directory{suffix} ({LogRedaction.Summarize(guestKey)}): {ex.Message}",
                ex);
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
                        removed.Close();
                        var tombstone = TryMoveToTombstone(removed.RootPath);
                        if (tombstone is not null)
                        {
                            tombstonesToDelete.Add(tombstone);
                        }

                        removedCount++;
                    }
                }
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
                    workspace.Close();
                }
            }
        }
    }

    private TimeSpan GetGuestRevocationTtl() =>
        TimeSpan.FromTicks(Math.Max(DefaultGuestRevocationTtl.Ticks, _limits.GuestMaxLifetime.Ticks));

    private static bool IsBusyForEviction(UserWorkspace workspace) =>
        workspace.HasWorkInFlight || workspace.IsSealedForAdoption;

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
                    throw UserFacingException.TooManyGuestWorkspaces();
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
                throw UserFacingException.TooManyGuestWorkspaces();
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
            if (!workspace.IsGuest || IsBusyForEviction(workspace))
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
        var removedWorkspace = false;
        string? tombstoneToDelete = null;

        var keyLock = GetKeyLock(workspaceKey);
        lock (keyLock)
        {
            if (!_workspaces.TryGetValue(workspaceKey, out var workspace)
                || !workspace.IsGuest
                || IsBusyForEviction(workspace))
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            if (workspace.ActiveTabs > 0 && now - workspace.CreatedUtc < _limits.GuestMaxLifetime)
            {
                return false;
            }

            if (_workspaces.TryRemove(workspaceKey, out var removed))
            {
                removed.Close();
                removedWorkspace = true;
                tombstoneToDelete = TryMoveToTombstone(removed.RootPath);
            }
        }

        if (!removedWorkspace)
        {
            return false;
        }

        // Measure and delete the detached directory strictly outside the key lock (CORE-06).
        if (tombstoneToDelete is not null)
        {
            freedBytes = StorageFileHelper.GetDirectorySizeBytes(tombstoneToDelete);
            TryDeleteDirectory(tombstoneToDelete);
        }

        return true;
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

    private void EnsureGlobalCapacity(
        string requestingWorkspaceKey,
        long additionalBytes,
        bool isGuest,
        bool alreadyReservedLocally)
    {
        var maxGlobalBytes = _limits.MaxGlobalStorageBytes;
        if (maxGlobalBytes <= 0)
        {
            return;
        }

        var incoming = Math.Max(0, additionalBytes);
        var uncountedIncoming = alreadyReservedLocally ? 0 : incoming;

        // Enforce the aggregate guest storage budget first so guests cannot crowd out signed-in users.
        if (isGuest && _limits.MaxGuestStorageBytes > 0)
        {
            EnsureCapacityBudget(
                requestingWorkspaceKey,
                uncountedIncoming,
                _limits.MaxGuestStorageBytes,
                guestsOnly: true);
        }

        EnsureCapacityBudget(
            requestingWorkspaceKey,
            uncountedIncoming,
            maxGlobalBytes,
            guestsOnly: false);
    }

    private void EnsureCapacityBudget(
        string requestingWorkspaceKey,
        long uncountedIncoming,
        long maxBytes,
        bool guestsOnly)
    {
        // Fast O(workspaces) in-memory check avoids walking the filesystem on the hot path
        // while accounting for in-flight space reservations across concurrent uploads.
        long cachedTotal = 0;
        foreach (var workspace in _workspaces.Values)
        {
            if (guestsOnly && !workspace.IsGuest)
            {
                continue;
            }

            cachedTotal += Math.Max(0, workspace.CachedCommittedBytes);
        }

        if (cachedTotal + uncountedIncoming <= maxBytes)
        {
            return;
        }

        // Only verify from disk and reclaim unreferenced files / evict eligible guests when approaching the cap.
        // Called strictly outside any workspace _quotaLock, so _globalCapacityLock cannot deadlock.
        lock (_globalCapacityLock)
        {
            var committed = GetAuthoritativeCommittedBytes(guestsOnly);
            if (committed + uncountedIncoming <= maxBytes)
            {
                return;
            }

            var needed = committed + uncountedIncoming - maxBytes;
            long reclaimed = 0;

            var cleanupTargets = guestsOnly
                ? _workspaces.Values.Where(static w => w.IsGuest)
                : _workspaces.Values.OrderByDescending(static w => w.IsGuest);

            foreach (var workspace in cleanupTargets)
            {
                if (reclaimed >= needed)
                {
                    break;
                }

                var cleaned = workspace.DeleteUnusedFiles(minAge: TimeSpan.Zero, bytesToFree: needed - reclaimed);
                reclaimed += cleaned.BytesFreed;
            }

            committed = GetAuthoritativeCommittedBytes(guestsOnly);
            if (committed + uncountedIncoming <= maxBytes)
            {
                return;
            }

            // Still over cap: evict oldest idle guest workspaces first, then TTL-expired guests.
            // Signed-in user workspaces are never evicted.
            needed = committed + uncountedIncoming - maxBytes;
            EvictEligibleGuestWorkspacesForBytes(requestingWorkspaceKey, needed);

            committed = GetAuthoritativeCommittedBytes(guestsOnly);
            if (committed + uncountedIncoming > maxBytes)
            {
                throw UserFacingException.GlobalStorageFull();
            }
        }
    }

    private long GetAuthoritativeCommittedBytes(bool guestsOnly)
    {
        var diskBytes = guestsOnly
            ? GetGuestDiskUsageBytes()
            : StorageFileHelper.GetDirectorySizeBytes(_baseRootPath);

        long reservedBytes = 0;
        foreach (var workspace in _workspaces.Values)
        {
            if (guestsOnly && !workspace.IsGuest)
            {
                continue;
            }

            reservedBytes += Math.Max(0, workspace.ReservedBytes);
        }

        return diskBytes + reservedBytes;
    }

    private Lock GetKeyLock(string workspaceKey) =>
        _keyLocks[GetKeyLockIndex(workspaceKey)];

    private static int GetKeyLockIndex(string workspaceKey) =>
        (int)((uint)StringComparer.Ordinal.GetHashCode(workspaceKey) % KeyLockStripeCount);

    private static GuestAdoptionResult MoveGuestContentsIntoUserWorkspace(
        IReadOnlyList<AudioFile> userTracksToImport,
        string? migrationSourceRoot,
        UserWorkspace userWorkspace,
        List<int> movedTrackIds)
    {
        Directory.CreateDirectory(userWorkspace.RootPath);

        var trackOrderByFileName = new Dictionary<string, int>(PathComparer);
        foreach (var track in userTracksToImport)
        {
            if (!string.IsNullOrWhiteSpace(track.FileName))
            {
                trackOrderByFileName[track.FileName] = track.Id;
            }
        }

        var remainingQuotaBytes = Math.Max(
            0,
            userWorkspace.QuotaBytes - userWorkspace.GetUsedBytes() - userWorkspace.ReservedBytes);
        var movedMap = new Dictionary<string, (string NewFileName, string NewFullPath)>(PathComparer);
        var destinationReservations = new List<WriteReservation>();
        var filesMoved = 0;
        var filesDroppedForQuota = 0;
        long bytesDroppedForQuota = 0;
        var filesFailed = 0;

        try
        {
            if (migrationSourceRoot is not null && Directory.Exists(migrationSourceRoot))
            {
                // Move newest referenced guest tracks first so quota-bounded adoption keeps the user's most recent work.
                var guestDiskFiles = new DirectoryInfo(migrationSourceRoot)
                    .EnumerateFiles()
                    .OrderByDescending(static f => f.LastWriteTimeUtc)
                    .ThenByDescending(f => trackOrderByFileName.TryGetValue(f.Name, out var id) ? id : -1)
                    .ThenBy(static f => f.Name, StringComparer.Ordinal)
                    .ToList();

                foreach (var fileInfo in guestDiskFiles)
                {
                    var sourcePath = fileInfo.FullName;

                    // Only migrate files referenced by real guest tracks; leave unreferenced leftovers,
                    // staging artifacts (.upload/.part/.ytdl), and internal Converted MP3 cache files in
                    // the tombstone so they are removed only when adoption succeeds.
                    if (!trackOrderByFileName.ContainsKey(fileInfo.Name))
                    {
                        continue;
                    }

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
                        // Leave quota-dropped files untouched in the tombstone so a mid-adoption
                        // failure never destroys source files before retry; tombstone deletion cleans
                        // them up once adoption succeeds.
                        filesDroppedForQuota++;
                        bytesDroppedForQuota += fileLength;
                        continue;
                    }

                    var (uniqueBaseName, destReservation) = userWorkspace.ReserveUniqueFileName(
                        baseName,
                        extension);
                    // Track destination reservation immediately so it can never leak; keep it alive
                    // until ImportTracks finishes (CORE-05).
                    destinationReservations.Add(destReservation);
                    var destinationPath = Path.Combine(userWorkspace.RootPath, uniqueBaseName + extension);

                    try
                    {
                        MoveOrCopyFile(sourcePath, destinationPath);
                        movedMap[fileInfo.Name] = (uniqueBaseName, destinationPath);
                        remainingQuotaBytes = Math.Max(0, remainingQuotaBytes - fileLength);
                        filesMoved++;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        destinationReservations.Remove(destReservation);
                        destReservation.Dispose();
                        StorageFileHelper.TryDeleteFile(destinationPath);
                        filesFailed++;
                        CoreDiagnostics.Warn(
                            $"Could not move guest file ({LogRedaction.Summarize(fileInfo.Name)}) to user workspace: {ex.Message}",
                            ex);
                    }
                }
            }

            return new GuestAdoptionResult(
                GuestAdoptionStatus.Completed,
                filesMoved,
                filesDroppedForQuota,
                bytesDroppedForQuota,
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
                        userWorkspace.AudioService.ImportTracks(imported);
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
                $"Could not detach workspace directory ({LogRedaction.Summarize(Path.GetFileName(directoryPath))}) via rename: {ex.Message}",
                ex);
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
                $"Could not detach workspace directory ({LogRedaction.Summarize(Path.GetFileName(directoryPath))}) via rename: {ex.Message}",
                ex);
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
            CoreDiagnostics.Warn($"Could not delete workspace directory '{Path.GetFileName(path)}'.");
        }

        return deleted;
    }
}
