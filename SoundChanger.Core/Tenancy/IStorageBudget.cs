namespace SoundChanger.Core.Tenancy;

internal interface IStorageBudget
{
    // Serialize local growth, global admission and rollback so other writers never see rejected bytes.
    void ReserveBytes(UserWorkspace requester, long bytes);

    // Check an estimate before queueing without reclaiming storage.
    void EnsureCanFit(UserWorkspace requester, long bytes);
}
