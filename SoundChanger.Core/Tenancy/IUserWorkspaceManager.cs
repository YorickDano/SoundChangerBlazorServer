namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspaceManager
{
    IUserWorkspace GetOrCreate(string workspaceKey, string? clientIp = null);

    bool TryGet(string workspaceKey, out IUserWorkspace? workspace);

    /// <summary>
    /// Returns <see langword="true"/> if a guest workspace key has been migrated
    /// to a signed-in user and must not be accepted again.
    /// Revocations are in memory. The host must clear all directories named by valid workspace
    /// keys before accepting requests after a restart.
    /// </summary>
    bool IsGuestKeyRevoked(string workspaceKey);

    /// <summary>
    /// Validates <paramref name="workspaceKey"/> and <paramref name="fileName"/>,
    /// verifies path containment and file existence,
    /// and returns the normalized full path on disk (or <see langword="null"/> if not found).
    /// </summary>
    string? ResolveFilePath(string workspaceKey, string fileName);

    Task<GuestAdoptionResult> MoveGuestWorkspaceToUserAsync(
        string guestWorkspaceKey,
        string userWorkspaceKey,
        CancellationToken cancellationToken = default);

    Task<MaintenanceResult> RunMaintenanceAsync(CancellationToken cancellationToken = default);

    /// <summary>Clear ephemeral workspace folders on startup while the host owns the instance lock.</summary>
    Task WipeStorageAsync(CancellationToken cancellationToken = default);
}

public readonly record struct MaintenanceResult(int InactiveWorkspaces, int OrphanedDirectories, FileCleanupResult UnusedFiles);
