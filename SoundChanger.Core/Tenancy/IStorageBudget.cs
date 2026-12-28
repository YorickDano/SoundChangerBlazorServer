namespace SoundChanger.Core.Tenancy;

internal interface IStorageBudget
{
    void EnsureCapacity(UserWorkspace requester, long incoming, bool alreadyReservedLocally);
}
