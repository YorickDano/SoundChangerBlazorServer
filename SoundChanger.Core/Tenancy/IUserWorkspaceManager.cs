namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspaceManager
{
    IUserWorkspace GetOrCreate(string workspaceKey, string? clientIp = null);

    bool TryGet(string workspaceKey, out IUserWorkspace? workspace);

    /// <summary>
    /// Returns <see langword="true"/> if a guest workspace key has been migrated
    /// to a signed-in user and must not be accepted again.
    /// In-memory only and lost on restart. Safe: startup cleanup deletes every workspace directory
    /// (<c>StorageCleanupWorker.CleanOnStartupAsync</c>), so a pre-restart key yields an empty workspace.
    /// </summary>
    bool IsGuestKeyRevoked(string workspaceKey);

    /// <summary>
    /// Validates <paramref name="workspaceKey"/> and <paramref name="fileName"/>,
    /// verifies path containment and file existence, marks an active workspace as accessed,
    /// and returns the normalized full path on disk (or <see langword="null"/> if not found).
    /// </summary>
    string? ResolveFilePath(string workspaceKey, string fileName);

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

    /// <summary>
    /// Deletes unused files older than <paramref name="minAge"/> across all
    /// active workspaces and returns total files and bytes freed.
    /// </summary>
    Task<FileCleanupResult> DeleteUnusedFilesAsync(
        TimeSpan minAge,
        CancellationToken cancellationToken = default);
}
