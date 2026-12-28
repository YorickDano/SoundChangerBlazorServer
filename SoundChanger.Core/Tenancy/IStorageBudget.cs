namespace SoundChanger.Core.Tenancy;

internal interface IStorageBudget
{
    Lock CapacityLock { get; }

    // Serialize local growth, global admission and rollback so other writers never see rejected bytes.
    void ReserveBytes(UserWorkspace requester, long bytes, long pendingDelta);

    // Check an estimate before queueing without reclaiming storage.
    void EnsureCanFit(UserWorkspace requester, long bytes);
}
