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

    /// <summary>
    /// Sweeps unreferenced files older than <paramref name="minAge"/> across all
    /// active workspaces and returns total files and bytes freed.
    /// </summary>
    Task<WorkspaceSweepResult> SweepUnreferencedFilesAsync(
        TimeSpan minAge,
        CancellationToken cancellationToken = default);
}

public readonly record struct WorkspaceSweepResult(int FilesRemoved, long BytesFreed);
