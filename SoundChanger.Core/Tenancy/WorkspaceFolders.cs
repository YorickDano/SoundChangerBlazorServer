using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

internal sealed class WorkspaceFolders(ILogger logger)
{
    private const string DeleteMarker = ".deleting-";
    private readonly ConcurrentDictionary<string, byte> _transfers = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsPendingDeletion(string? directoryName)
    {
        if (string.IsNullOrWhiteSpace(directoryName))
        {
            return false;
        }

        var markerIndex = directoryName.IndexOf(DeleteMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex <= 0)
        {
            return false;
        }

        var keyPrefix = directoryName[..markerIndex];
        return WorkspaceKey.IsValid(keyPrefix)
            && Guid.TryParseExact(directoryName.AsSpan(markerIndex + DeleteMarker.Length), "N", out _);
    }

    public bool IsInUse(string folder) => _transfers.ContainsKey(folder);

    public void EndTransfer(string folder) => _transfers.TryRemove(folder, out _);

    public string? TryRenameForDeletion(string path, bool forTransfer = false)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }

        var folder = $"{path}{DeleteMarker}{Guid.NewGuid():N}";
        if (forTransfer)
        {
            // Cleanup can see the folder as soon as the rename completes.
            _transfers[folder] = 0;
        }

        try
        {
            Directory.Move(path, folder);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (forTransfer)
            {
                EndTransfer(folder);
            }
            logger.LogWarning(
                "Could not detach workspace directory ({Directory}) via rename: {Error}",
                LogRedaction.Summarize(Path.GetFileName(path)),
                LogRedaction.DescribeException(ex, folder, path));
            return null;
        }
    }

    public void TryRestore(
        string folder,
        string guestRootPath,
        string guestKey,
        string? context)
    {
        if (!Directory.Exists(folder) || Directory.Exists(guestRootPath))
        {
            return;
        }

        try
        {
            Directory.Move(folder, guestRootPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var suffix = string.IsNullOrEmpty(context) ? string.Empty : $" {context}";
            logger.LogWarning(
                "Could not restore guest workspace directory{Suffix} ({GuestKey}): {Error}",
                suffix,
                LogRedaction.Summarize(guestKey),
                LogRedaction.DescribeException(ex, folder, guestRootPath));
        }
    }

    internal Func<string, bool> DeleteDirectory { get; set; } = StorageFileHelper.TryDeleteDirectory;

    public bool TryDelete(string path)
    {
        var deleted = DeleteDirectory(path);
        if (!deleted && Directory.Exists(path))
        {
            logger.LogWarning(
                "Could not delete workspace directory ({Directory}).",
                LogRedaction.Summarize(Path.GetFileName(path)));
        }

        return deleted;
    }
}
