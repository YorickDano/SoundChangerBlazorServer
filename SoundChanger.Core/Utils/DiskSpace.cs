using System.Runtime.InteropServices;

namespace SoundChanger.Core.Utils;

internal static class DiskSpace
{
    // DriveInfo normalizes Windows paths to a drive letter, losing nested mount points and UNC shares.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetDiskFreeSpaceExW(string directory, out long available, nint total, nint free);

    public static long? TryGetAvailableFreeSpace(string storageRoot)
    {
        try
        {
            if (!Directory.Exists(storageRoot))
            {
                return null;
            }

            if (OperatingSystem.IsWindows())
            {
                // UNC share paths require a trailing separator.
                var directory = Path.EndsInDirectorySeparator(storageRoot)
                    ? storageRoot
                    : storageRoot + Path.DirectorySeparatorChar;
                return GetDiskFreeSpaceExW(directory, out var available, 0, 0) != 0 ? available : null;
            }

            // Unix statvfs accepts a directory anywhere on the volume.
            var drive = new DriveInfo(storageRoot);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
