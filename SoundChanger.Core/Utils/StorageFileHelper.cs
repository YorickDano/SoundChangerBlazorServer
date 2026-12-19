namespace SoundChanger.Core.Utils;

/// <summary>
/// Shared filesystem measurement and cleanup helpers used by workspace storage
/// accounting and background file cleanup.
/// </summary>
public static class StorageFileHelper
{
    private static readonly EnumerationOptions RecursiveEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true
    };

    public static long GetDirectorySizeBytes(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(rootPath).EnumerateFiles("*", RecursiveEnumerationOptions))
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

    public static DateTime GetAgeCutoffUtc(DateTime nowUtc, TimeSpan minAge) =>
        minAge > TimeSpan.Zero ? nowUtc - minAge : DateTime.MaxValue;

    public static bool TryDeleteFile(FileInfo file, out long freedBytes)
    {
        ArgumentNullException.ThrowIfNull(file);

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

    public static bool TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
