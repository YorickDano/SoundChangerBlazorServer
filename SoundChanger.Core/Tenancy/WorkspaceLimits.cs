using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

internal sealed class WorkspaceLimits(WorkspaceManager manager, WorkspaceCleanup cleanup, AudioLimitsOptions limits)
    : IStorageBudget
{
    public Lock CapacityLock { get; } = new();
    internal Func<string, long?> AvailableFreeSpace { get; set; } = DiskSpace.TryGetAvailableFreeSpace;

    public void CheckGuestLimits(string incomingWorkspaceKey, string clientIp, List<RemovedWorkspace> removed)
    {
        EnsureBucket(w => w.OwnerClientIp == clientIp, limits.MaxGuestWorkspacesPerIp);
        if (ClientNetwork.FromNormalizedIp(clientIp) is { } network)
        {
            EnsureBucket(w => w.OwnerClientNetwork == network, limits.MaxGuestWorkspacesPerNetwork);
        }
        EnsureBucket(static _ => true, limits.MaxLiveGuestWorkspaces);

        void EnsureBucket(Func<UserWorkspace, bool> inBucket, int max)
        {
            int CountGuests() => manager.All.Count(w => w.IsGuest && inBucket(w));
            var needed = CountGuests() - max + 1;
            if (needed <= 0)
            {
                return;
            }

            foreach (var candidate in Candidates(incomingWorkspaceKey, CapacityScope.Guests, inBucket))
            {
                if (manager.TryRemove(candidate, WorkspaceCloseReason.Evicted, removed) && --needed == 0)
                {
                    break;
                }
            }

            if (needed > 0)
            {
                throw UserFacingException.TooManyGuestWorkspaces();
            }
        }
    }

    private enum CapacityScope { All, Guests, Users }

    private static bool InScope(UserWorkspace workspace, CapacityScope scope) =>
        scope == CapacityScope.All || workspace.IsGuest == (scope == CapacityScope.Guests);

    private IEnumerable<UserWorkspace> Candidates(string excludeKey, CapacityScope scope,
        Func<UserWorkspace, bool>? inBucket = null) =>
        cleanup.OrderForRemoval(manager.All.Where(w =>
            w.WorkspaceKey != excludeKey && InScope(w, scope) && (inBucket is null || inBucket(w))));

    void IStorageBudget.EnsureCanFit(UserWorkspace requester, long bytes)
    {
        lock (CapacityLock)
        {
            Check(requester.IsGuest ? limits.MaxGuestStorageBytes : limits.MaxUserStorageBytes,
                requester.IsGuest ? CapacityScope.Guests : CapacityScope.Users);
            Check(limits.MaxGlobalStorageBytes, CapacityScope.All);
        }

        void Check(long limit, CapacityScope scope)
        {
            if (ChargedBytes(requester, scope) > limit - bytes ||
                (SumCommitted(scope) > limit - bytes && !Candidates(requester.WorkspaceKey, scope).Any()))
            {
                throw UserFacingException.GlobalStorageFull();
            }
        }
    }

    void IStorageBudget.ReserveBytes(UserWorkspace requester, long bytes, long pendingDelta)
    {
        var removed = new List<RemovedWorkspace>();
        try
        {
            lock (CapacityLock)
            {
                requester.EnsureOpen();
                requester.ChangeLocalWriteBytes(bytes, pendingDelta);
                try
                {
                    EnsureBudget(requester, requester.IsGuest ? limits.MaxGuestStorageBytes : limits.MaxUserStorageBytes,
                        requester.IsGuest ? CapacityScope.Guests : CapacityScope.Users, removed);
                    EnsureBudget(requester, limits.MaxGlobalStorageBytes, CapacityScope.All, removed);
                    if (removed.Count == 0)
                    {
                        EnsureHostFreeDiskSpace();
                        return;
                    }
                }
                catch
                {
                    requester.ChangeLocalWriteBytes(-bytes, -pendingDelta);
                    throw;
                }
            }
        }
        finally
        {
            manager.FinishRemoval(removed);
        }

        // Keep the reservation charged until the OS confirms the space was actually freed.
        lock (CapacityLock)
        {
            try
            {
                EnsureHostFreeDiskSpace();
            }
            catch
            {
                requester.ChangeLocalWriteBytes(-bytes, -pendingDelta);
                throw;
            }
        }
    }

    private static long ChargedBytes(UserWorkspace workspace, CapacityScope scope) =>
        scope == CapacityScope.All ? workspace.WriteBytes + workspace.UsedBytes : workspace.CommittedBytes;

    private long SumCommitted(CapacityScope scope)
    {
        long total = 0;
        foreach (var workspace in manager.All)
        {
            if (InScope(workspace, scope))
            {
                total += ChargedBytes(workspace, scope);
            }
        }

        return total;
    }

    private void EnsureBudget(UserWorkspace requester, long limit, CapacityScope scope, List<RemovedWorkspace> removed)
    {
        if (SumCommitted(scope) <= limit)
        {
            return;
        }

        // Guest admission or maintenance may already have reclaimed space. Recheck
        // under the registry lock so a stale total cannot evict an extra workspace.
        lock (manager.RegistryLock)
        {
            var needed = SumCommitted(scope) - limit;
            if (needed <= 0)
            {
                return;
            }

            var candidates = Candidates(requester.WorkspaceKey, scope)
                .Where(static w => w.CommittedBytes > 0)
                .ToArray();
            if (candidates.Sum(static w => w.CommittedBytes) < needed)
            {
                throw UserFacingException.GlobalStorageFull();
            }

            foreach (var victim in candidates)
            {
                var freed = victim.CommittedBytes;
                if (manager.TryRemove(victim, WorkspaceCloseReason.Evicted, removed))
                {
                    needed -= freed;
                    if (needed <= 0)
                    {
                        return;
                    }
                }
            }

            throw UserFacingException.GlobalStorageFull();
        }
    }

    private void EnsureHostFreeDiskSpace()
    {
        // Sample outstanding writes first. A writer can finish and release during the OS probe.
        var reserved = manager.All.Sum(static ws => ws.PendingWriteBytes);
        if (AvailableFreeSpace(manager.RootPath) is { } free && free - reserved < limits.MinFreeDiskBytes)
        {
            throw UserFacingException.GlobalStorageFull();
        }
    }

    public WriteReservation? TryReserveImport(UserWorkspace destination, long bytes)
    {
        var removed = new List<RemovedWorkspace>();
        try
        {
            // Ownership changes pools. The source is still registered, so skip global and disk checks.
            lock (CapacityLock)
            {
                var reservation = destination.TryReserveForImport(bytes);
                if (reservation is null)
                {
                    return null;
                }

                try
                {
                    EnsureBudget(destination, limits.MaxUserStorageBytes, CapacityScope.Users, removed);
                    return reservation;
                }
                catch (UserFacingException)
                {
                    reservation.Dispose();
                    return null;
                }
                catch
                {
                    reservation.Dispose();
                    throw;
                }
            }
        }
        finally
        {
            manager.FinishRemoval(removed);
        }
    }
}
