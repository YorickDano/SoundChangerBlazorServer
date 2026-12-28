namespace SoundChanger.Core.Utils;

internal static class DiskSpace
{
    public static long? TryGetAvailableFreeSpace(string storageRoot)
    {
        try
        {
            // Unix statvfs accepts a nested directory on the mount. Windows needs the drive root.
            if (!Directory.Exists(storageRoot))
            {
                return null;
            }

            var probe = OperatingSystem.IsWindows() ? Path.GetPathRoot(storageRoot) : storageRoot;
            if (string.IsNullOrWhiteSpace(probe))
            {
                return null;
            }

            var drive = new DriveInfo(probe);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
