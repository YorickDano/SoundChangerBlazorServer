namespace SoundChanger.Core.Tenancy;

internal interface IStorageBudget
{
    // The requester has already reserved the bytes locally.
    void EnsureCapacity(UserWorkspace requester);

    // Check an estimate before queueing without reclaiming storage.
    void EnsureCanFit(UserWorkspace requester, long bytes);
}
