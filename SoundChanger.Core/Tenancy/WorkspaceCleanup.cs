using Microsoft.Extensions.Logging;
using SoundChanger.Core.Options;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

internal sealed class WorkspaceCleanup(
    WorkspaceManager manager,
    WorkspaceOptions settings,
    AudioLimitsOptions limits,
    TimeProvider clock,
    ILogger<WorkspaceCleanup> logger)
{
    private enum Priority { IdleGuest, SilentTabGuest, ExpiredGuest, IdleUser }

    private static bool Busy(UserWorkspace workspace) =>
        workspace.HasWorkInFlight || workspace.ReservedBytes > 0 || workspace.IsSealedForAdoption;

    public bool CanRemove(UserWorkspace workspace, WorkspaceCloseReason reason)
    {
        var now = clock.GetUtcNow();
        if (reason == WorkspaceCloseReason.Evicted)
        {
            return GetPriority(workspace, now) is not null;
        }

        var timeout = workspace.IsGuest ? settings.GuestIdleTimeout : settings.UserIdleTimeout;
        var expired = workspace.IsGuest && now - workspace.CreatedUtc >= limits.GuestMaxLifetime;
        var idle = workspace.ActiveTabs == 0 && now - workspace.LastAccessedUtc >= timeout;
        return (expired || idle) && !Busy(workspace);
    }

    private Priority? GetPriority(UserWorkspace workspace, DateTimeOffset now)
    {
        if (Busy(workspace))
        {
            return null;
        }
        if (!workspace.IsGuest)
        {
            return workspace.ActiveTabs == 0 ? Priority.IdleUser : null;
        }
        if (workspace.ActiveTabs == 0)
        {
            return Priority.IdleGuest;
        }
        if (now - workspace.LastAccessedUtc >= limits.GuestTabIdle)
        {
            return Priority.SilentTabGuest;
        }
        return now - workspace.CreatedUtc >= limits.GuestMaxLifetime ? Priority.ExpiredGuest : null;
    }

    public IEnumerable<UserWorkspace> OrderForRemoval(IEnumerable<UserWorkspace> candidates)
    {
        var now = clock.GetUtcNow();
        return candidates.Select(w => (Workspace: w, Order: GetPriority(w, now)))
            .Where(item => item.Order.HasValue)
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Workspace.LastAccessedUtc)
            .ThenBy(item => item.Workspace.CreatedUtc)
            .Select(item => item.Workspace);
    }

    public MaintenanceResult Run(CancellationToken ct)
    {
        var removed = new List<RemovedWorkspace>();
        int orphaned = 0, files = 0;
        long bytes = 0;
        var now = clock.GetUtcNow();

        Step(() =>
        {
            try
            {
                foreach (var workspace in manager.All)
                {
                    ct.ThrowIfCancellationRequested();
                    manager.TryRemove(workspace, WorkspaceCloseReason.Expired, removed);
                }
            }
            finally
            {
                manager.FinishRemoval(removed);
            }
        });

        Step(() =>
        {
            if (!Directory.Exists(manager.RootPath))
            {
                return;
            }

            var cutoff = now.UtcDateTime - settings.GuestIdleTimeout;
            foreach (var folder in new DirectoryInfo(manager.RootPath).EnumerateDirectories())
            {
                Step(() =>
                {
                    if (RemoveOrphan(folder, cutoff))
                    {
                        orphaned++;
                    }
                });
            }
        });

        foreach (var workspace in manager.All)
        {
            if (workspace.IsClosed || workspace.IsSealedForAdoption)
            {
                continue;
            }

            Step(() =>
            {
                var cleaned = workspace.DeleteUnusedFiles(limits.UnreferencedFileTtl);
                files += cleaned.FilesRemoved;
                bytes += cleaned.BytesFreed;
                if (!workspace.HasReservedPaths
                    && WorkspaceAccounting.IsDrifted(workspace.MeasureDiskBytes(), workspace.CommittedBytes))
                {
                    logger.LogWarning("Workspace {Workspace} holds more on disk than accounted.",
                        LogRedaction.Summarize(workspace.WorkspaceKey));
                }
            });
        }

        ct.ThrowIfCancellationRequested();
        manager.ForgetExpiredKeys(now);
        return new MaintenanceResult(removed.Count, orphaned, new FileCleanupResult(files, bytes));

        void Step(Action action)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                action();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Workspace cleanup step failed ({FailureType}).", ex.GetType().Name);
            }
        }
    }

    private bool RemoveOrphan(DirectoryInfo folder, DateTime cutoff)
    {
        if (WorkspaceFolders.IsPendingDeletion(folder.Name))
        {
            if (!manager.Folders.IsInUse(folder.FullName))
            {
                manager.Folders.TryDelete(folder.FullName);
            }
            return false;
        }

        if (!WorkspaceKey.IsValid(folder.Name) || folder.LastWriteTimeUtc > cutoff)
        {
            return false;
        }

        string? pending;
        lock (manager.RegistryLock)
        {
            if (manager.Find(folder.Name) is not null)
            {
                return false;
            }
            pending = manager.Folders.TryRenameForDeletion(folder.FullName);
        }
        return pending is not null && manager.Folders.TryDelete(pending);
    }

    public void Wipe(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(manager.RootPath);

        var directoryInfo = new DirectoryInfo(manager.RootPath);

        foreach (var subdirectory in directoryInfo.EnumerateDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isWorkspace = WorkspaceKey.IsValid(subdirectory.Name);
            if (!isWorkspace && !WorkspaceFolders.IsPendingDeletion(subdirectory.Name))
            {
                continue;
            }

            try
            {
                subdirectory.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Media paths can be resolved before a workspace is registered in memory.
                if (isWorkspace)
                {
                    throw new InvalidOperationException(
                        "Could not clear a previous audio workspace. Check Storage:AudioPath permissions and file locks.",
                        ex);
                }

                logger.LogWarning("Could not remove detached audio directory ({DirectorySummary}, {FailureType}).",
                    LogRedaction.Summarize(subdirectory.Name), ex.GetType().Name);
            }
        }
    }
}
