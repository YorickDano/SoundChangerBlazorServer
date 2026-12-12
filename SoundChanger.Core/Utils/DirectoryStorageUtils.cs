namespace SoundChanger.Core.Utils;

/// <summary>
/// Shared filesystem measurement and cleanup helpers used by workspace storage
/// accounting and background file sweepers.
/// </summary>
public static class DirectoryStorageUtils
{
    public static long GetDirectorySizeBytes(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(rootPath).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    total += file.Length;
                }
                catch (FileNotFoundException)
                {
                    // Deleted between enumeration and stat.
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
        }

        return total;
    }

    public static DateTime ComputeCutoffUtc(DateTime nowUtc, TimeSpan minAge) =>
        minAge > TimeSpan.Zero ? nowUtc - minAge : DateTime.MaxValue;

    public static bool TryDeleteFileWithSize(FileInfo file, out long freedBytes)
    {
        try
        {
            var length = file.Length;
            file.Delete();
            freedBytes = length;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            freedBytes = 0;
            return false;
        }
    }
}
