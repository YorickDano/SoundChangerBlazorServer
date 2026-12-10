namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspaceManager
{
    IUserWorkspace GetOrCreate(string workspaceKey);

    bool TryGet(string workspaceKey, out IUserWorkspace? workspace);

    IReadOnlyCollection<string> GetActiveWorkspaceKeys();

    Task AdoptGuestWorkspaceAsync(
        string guestWorkspaceKey,
        string userWorkspaceKey,
        CancellationToken cancellationToken = default);

    Task<int> EvictIdleWorkspacesAsync(
        TimeSpan guestIdleTimeout,
        TimeSpan userIdleTimeout,
        CancellationToken cancellationToken = default);

    Task<int> SweepOrphanedDirectoriesAsync(
        TimeSpan orphanIdleTimeout,
        CancellationToken cancellationToken = default);

    Task RemoveWorkspaceAsync(
        string workspaceKey,
        CancellationToken cancellationToken = default);
}
