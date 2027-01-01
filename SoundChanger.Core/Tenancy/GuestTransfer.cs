using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

internal sealed class GuestTransfer(
    WorkspaceManager manager,
    WorkspaceLimits storage,
    AudioLimitsOptions limits,
    TimeProvider clock,
    ILogger<GuestTransfer> logger)
{
    private const int MaxPartialFailureRetries = 5;
    private const int ForcedAdoptionAttempts = 30;
    private static readonly TimeSpan AdoptionPollInterval = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, string> _preservedFailedTombstones = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _adoptionsInProgress = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _pendingAdoptions = new(StringComparer.Ordinal);

    private sealed class AdoptionProgress
    {
        public Dictionary<string, long> QuotaDrops { get; } = new(WorkspacePathGuard.PathComparer);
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
        2 * (limits.DownloadTimeout > limits.ProcessingTimeout ? limits.DownloadTimeout : limits.ProcessingTimeout);

    internal Task? GetPendingAdoptionTask(string guestKey) =>
        _pendingAdoptions.TryGetValue(guestKey, out var task) ? task : null;

    public Task<GuestAdoptionResult> MoveAsync(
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
            var guestRootPath = Path.Combine(manager.RootPath, guestKey);
            UserWorkspace? guestWorkspace;
            IReadOnlyList<AudioFile> guestSnapshot = [];
            string? tombstone = null;

            // Seal and rename together. Only revoke the guest key once the transfer succeeds.
            lock (manager.RegistryLock)
            {
                guestWorkspace = manager.Find(guestKey);
                var hasPreservedTombstone = _preservedFailedTombstones.TryGetValue(guestKey, out var existingTombstone);
                var dirExists = Directory.Exists(guestRootPath);

                if (guestWorkspace is null && !dirExists && !hasPreservedTombstone)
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
                    tombstone = manager.Folders.TryRenameForDeletion(guestRootPath, forTransfer: true);
                    if (tombstone is null)
                    {
                        return (AdoptionAttemptStatus.RetryLater, null);
                    }
                }
            }

            var userTracksToImport = guestSnapshot
                .Where(static t => t.Kind != AudioFileKind.Converted)
                .ToList();

            GuestAdoptionResult migrationResult;

            try
            {
                if (guestWorkspace is not null && userTracksToImport.Count > 0)
                {
                    var userWorkspace = (UserWorkspace)manager.GetOrCreate(userKey);

                    migrationResult = MoveTracks(
                        userTracksToImport,
                        tombstone,
                        userWorkspace,
                        guestWorkspace,
                        progress);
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
                logger.LogWarning(
                    "Guest workspace adoption failed ({GuestKey} -> {UserKey}): {ExceptionType}",
                    LogRedaction.Summarize(guestKey),
                    LogRedaction.Summarize(userKey),
                    ex.GetType().Name);
                RestoreFailedAdoption(guestKey, guestRootPath, tombstone);
                return (AdoptionAttemptStatus.RetryLater, null);
            }

            if (migrationResult.FilesFailed > 0 && !acceptFailures)
            {
                RestoreFailedAdoption(guestKey, guestRootPath, tombstone);
                return (AdoptionAttemptStatus.PartialFailure, null);
            }

            var cancelled = manager.CompleteTransfer(guestKey, force);

            if (tombstone is not null)
            {
                try
                {
                    manager.Folders.TryDelete(tombstone);
                }
                finally
                {
                    _preservedFailedTombstones.TryRemove(guestKey, out _);
                    manager.Folders.EndTransfer(tombstone);
                }
            }

            var notifyMoved = guestWorkspace is not null ? guestWorkspace.NotifyMoved : (Action?)null;
            return (AdoptionAttemptStatus.Completed, migrationResult with
            {
                JobsCancelled = cancelled,
                NotifyMovedCallback = notifyMoved
            });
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
            var deadline = clock.GetUtcNow() + AdoptionMaxWait;
            var forcedAttempts = 0;
            var partialFailures = initialStatus == AdoptionAttemptStatus.PartialFailure ? 1 : 0;

            while (true)
            {
                await Task.Delay(AdoptionPollInterval, clock).ConfigureAwait(false);

                var force = clock.GetUtcNow() >= deadline;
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
            logger.LogWarning(
                "Deferred guest adoption crashed ({GuestKey} -> {UserKey}): {ExceptionType}",
                LogRedaction.Summarize(guestKey),
                LogRedaction.Summarize(userKey),
                ex.GetType().Name);
            try
            {
                GiveUpAdoption(guestKey, userKey, "after an unexpected error");
            }
            catch (Exception giveUpEx)
            {
                logger.LogWarning(
                    "Failed to clean up after deferred adoption crash ({GuestKey}): {ExceptionType}",
                    LogRedaction.Summarize(guestKey),
                    giveUpEx.GetType().Name);
            }
        }
        finally
        {
            _pendingAdoptions.TryRemove(guestKey, out _);
            completion.TrySetResult();
        }
    }

    private void RestoreFailedAdoption(string guestKey, string guestRootPath, string? tombstone)
    {
        if (tombstone is not null)
        {
            lock (manager.RegistryLock)
            {
                manager.Folders.TryRestore(tombstone, guestRootPath, guestKey, context: null);

                // Keep the tombstone tracked by guestKey if rollback rename failed so orphan cleanup
                // cannot delete unmigrated files and the next retry can pick it up in O(1).
                if (!Directory.Exists(tombstone))
                {
                    _preservedFailedTombstones.TryRemove(guestKey, out _);
                    manager.Folders.EndTransfer(tombstone);
                }
                else
                {
                    _preservedFailedTombstones[guestKey] = tombstone;
                }
            }
        }
    }

    private void GiveUpAdoption(string guestKey, string userKey, string reason)
    {
        var guestRootPath = Path.Combine(manager.RootPath, guestKey);
        lock (manager.RegistryLock)
        {
            if (manager.Find(guestKey) is { } guest)
            {
                guest.UnsealAfterFailedAdoption();
            }

            if (_preservedFailedTombstones.TryRemove(guestKey, out var strandedTombstone))
            {
                manager.Folders.TryRestore(strandedTombstone, guestRootPath, guestKey, context: "on give-up");

                // Always release tracking on give-up so orphan cleanup can reclaim disk space if restore failed.
                manager.Folders.EndTransfer(strandedTombstone);
            }
        }

        ApplyAdoptionNotice(userKey, new GuestAdoptionResult(GuestAdoptionStatus.Failed));
        logger.LogWarning(
            "Gave up adopting guest workspace ({GuestKey} -> {UserKey}) {Reason}.",
            LogRedaction.Summarize(guestKey),
            LogRedaction.Summarize(userKey),
            reason);
    }

    private void ApplyAdoptionNotice(string userWorkspaceKey, GuestAdoptionResult result)
    {
        if (result.RequiresAttention)
        {
            var userWorkspace = (UserWorkspace)manager.GetOrCreate(userWorkspaceKey);
            userWorkspace.ApplyAdoptionNotice(result);
            return;
        }

        if (manager.Find(userWorkspaceKey) is { } existingUserWorkspace)
        {
            existingUserWorkspace.ApplyAdoptionNotice(result);
        }
    }

    // A version inherits the priority of its own timestamp, but its original must
    // be admitted first. Other branches still compete by recency, one file at a time.
    internal static IEnumerable<FileInfo> OrderForAdoption(
        string root, IReadOnlyDictionary<string, AudioFile> tracks)
    {
        var files = new DirectoryInfo(root).EnumerateFiles()
            .Where(f => tracks.ContainsKey(f.Name))
            .OrderByDescending(static f => f.LastWriteTimeUtc)
            .ThenByDescending(f => tracks[f.Name].Id)
            .ThenBy(static f => f.Name, StringComparer.Ordinal)
            .ToList();

        var originals = new Dictionary<Guid, FileInfo>();
        List<FileInfo>? extraOriginals = null;
        foreach (var file in files)
        {
            var track = tracks[file.Name];
            if (track.Edits.IsEmpty && !originals.TryAdd(track.SourceId, file))
            {
                (extraOriginals ??= []).Add(file);
            }
        }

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

        if (extraOriginals is not null)
        {
            foreach (var extra in extraOriginals)
            {
                yield return extra;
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

    private GuestAdoptionResult MoveTracks(
        IReadOnlyList<AudioFile> userTracksToImport,
        string? migrationSourceRoot,
        UserWorkspace userWorkspace,
        UserWorkspace guestWorkspace,
        AdoptionProgress progress)
    {
        var tracksByFileName = new Dictionary<string, AudioFile>(WorkspacePathGuard.PathComparer);
        var originalOrder = new Dictionary<int, int>(userTracksToImport.Count);
        for (var i = 0; i < userTracksToImport.Count; i++)
        {
            var track = userTracksToImport[i];
            originalOrder[track.Id] = i;
            if (!string.IsNullOrWhiteSpace(track.FileName))
            {
                tracksByFileName[track.FileName] = track;
            }
        }

        var importReservations = new List<WriteReservation>();
        long deferredEditBytes = 0;
        var filesFailed = 0;

        try
        {
            if (migrationSourceRoot is not null && Directory.Exists(migrationSourceRoot))
            {
                var availableSources = progress.ImportedIds.Count == 0
                    ? new HashSet<Guid>()
                    : PinPreviouslyMovedSources(userWorkspace, userTracksToImport, importReservations);

                var candidateItems = new List<CommitItem>();
                var itemLengths = new Dictionary<string, long>(WorkspacePathGuard.PathComparer);

                foreach (var fileInfo in OrderForAdoption(migrationSourceRoot, tracksByFileName))
                {
                    var track = tracksByFileName[fileInfo.Name];
                    var sourcePath = fileInfo.FullName;
                    if (progress.QuotaDrops.ContainsKey(fileInfo.Name))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(sourcePath)))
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

                    itemLengths[sourcePath] = fileLength;
                    candidateItems.Add(new CommitItem(sourcePath, track, Info: null, RetainedSourcePath: retained));
                }

                userWorkspace.CommitFiles(
                    candidateItems,
                    register: moved =>
                    {
                        var ordered = moved
                            .OrderBy(t => originalOrder.GetValueOrDefault(t.Id, int.MaxValue))
                            .ToList();
                        // CommitFiles has already normalized paths and measured both files. Switch
                        // ownership in memory before admitting another writer or notifying the UI.
                        IReadOnlyList<AudioFile> added;
                        var movedIds = ordered.Select(t => t.Id).ToHashSet();
                        lock (storage.CapacityLock)
                        {
                            added = userWorkspace.Library.ImportWithoutNotification(ordered);
                            guestWorkspace.Library.DetachTransferredTracks(movedIds);
                            ReleaseImports();
                        }

                        userWorkspace.Library.RaiseChanged();
                        guestWorkspace.Library.RaiseChanged();
                        foreach (var (original, current) in ordered.Zip(added))
                        {
                            progress.ImportedIds[original.Id] = current.Id;
                            if (original.ParentId is { } parent && current.ParentId is null)
                            {
                                progress.PendingParents[current.Id] = parent;
                            }
                        }

                        userWorkspace.Library.ResolveImportedParents(progress.PendingParents, progress.ImportedIds);
                        return added;
                    },
                    skipFailed: true,
                    beforeItemMove: item =>
                    {
                        var track = item.Template;
                        var fileLength = itemLengths[item.SourcePath];

                        var dropped = progress.DroppedSources.Contains(track.SourceId);
                        var fits = fileLength <= userWorkspace.QuotaBytes - userWorkspace.CommittedBytes - deferredEditBytes;
                        if (!track.Edits.IsEmpty && !dropped && !availableSources.Contains(track.SourceId))
                        {
                            // Keep this edit ahead of older tracks without claiming shared storage until its source moves.
                            if (fits)
                            {
                                deferredEditBytes += fileLength;
                            }

                            filesFailed++;
                            return false;
                        }

                        var reservation = dropped || !fits ? null : storage.TryReserveImport(userWorkspace, fileLength);
                        if (reservation is null)
                        {
                            progress.DropForQuota(track, fileLength);
                            return false;
                        }

                        // Keep the newest file's place through registration, even if its move needs a retry.
                        importReservations.Add(reservation);
                        return true;
                    },
                    onItemFailed: (item, ex) =>
                    {
                        filesFailed++;
                        logger.LogWarning(
                            "Could not move guest file ({File}) to user workspace: {Error}",
                            LogRedaction.Summarize(Path.GetFileName(item.SourcePath)),
                            LogRedaction.DescribeException(ex, item.SourcePath, userWorkspace.RootPath));
                    },
                    onItemMoved: (item, _) =>
                    {
                        if (item.Template.Edits.IsEmpty)
                        {
                            availableSources.Add(item.Template.SourceId);
                        }
                    });
            }

            return new GuestAdoptionResult(
                GuestAdoptionStatus.Completed,
                progress.ImportedIds.Count,
                progress.QuotaDrops.Count,
                progress.QuotaDrops.Values.Sum(),
                filesFailed);
        }
        finally
        {
            ReleaseImports();
        }

        void ReleaseImports()
        {
            foreach (var reservation in importReservations)
            {
                reservation.Dispose();
            }

            importReservations.Clear();
        }
    }
}
