using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Fails fast at startup if <c>Storage:AudioPath</c> is misconfigured to equal
/// or enclose sensitive application paths (content root, SQLite database, or
/// Data Protection keys), preventing startup/orphan cleanup from targeting them.
/// </summary>
public static class StoragePathValidator
{
    public static void ValidateAudioPath(
        string audioPath,
        string contentRootPath,
        string databasePath,
        string dataProtectionKeysPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audioPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataProtectionKeysPath);

        if (WorkspacePathGuard.IsSameOrWithinRoot(audioPath, contentRootPath))
        {
            throw new InvalidOperationException(
                $"Storage:AudioPath ('{audioPath}') cannot equal or be an ancestor of the application content root ('{contentRootPath}').");
        }

        if (WorkspacePathGuard.IsSameOrWithinRoot(audioPath, databasePath))
        {
            throw new InvalidOperationException(
                $"Storage:AudioPath ('{audioPath}') cannot equal or be an ancestor of the SQLite database path ('{databasePath}').");
        }

        if (WorkspacePathGuard.IsSameOrWithinRoot(audioPath, dataProtectionKeysPath))
        {
            throw new InvalidOperationException(
                $"Storage:AudioPath ('{audioPath}') cannot equal or be an ancestor of the Data Protection keys path ('{dataProtectionKeysPath}').");
        }
    }
}
