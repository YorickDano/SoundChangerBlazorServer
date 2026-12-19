namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspaceManager
{
    IUserWorkspace GetOrCreate(string workspaceKey, string? clientIp = null);

    bool TryGet(string workspaceKey, out IUserWorkspace? workspace);

    IReadOnlyCollection<string> GetActiveWorkspaceKeys();

    Task<GuestAdoptionResult> MoveGuestWorkspaceToUserAsync(
        string guestWorkspaceKey,
        string userWorkspaceKey,
        CancellationToken cancellationToken = default);

    Task<int> RemoveInactiveWorkspacesAsync(
        TimeSpan guestIdleTimeout,
        TimeSpan userIdleTimeout,
        CancellationToken cancellationToken = default);

    Task<int> DeleteOrphanedDirectoriesAsync(
        TimeSpan orphanIdleTimeout,
        CancellationToken cancellationToken = default);

    Task RemoveWorkspaceAsync(
        string workspaceKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes unused files older than <paramref name="minAge"/> across all
    /// active workspaces and returns total files and bytes freed.
    /// </summary>
    Task<FileCleanupResult> DeleteUnusedFilesAsync(
        TimeSpan minAge,
        CancellationToken cancellationToken = default);
}
