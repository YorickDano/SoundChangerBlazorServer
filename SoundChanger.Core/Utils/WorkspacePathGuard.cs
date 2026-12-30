namespace SoundChanger.Core.Utils;

public static class WorkspacePathGuard
{
    /// <summary>
    /// Platform-matching comparer for workspace paths and file names
    /// (<see cref="StringComparer.OrdinalIgnoreCase"/> on Windows, <see cref="StringComparer.Ordinal"/> otherwise).
    /// </summary>
    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsWithinRoot(string rootPath, string candidatePath) =>
        IsRelativeToRoot(rootPath, candidatePath, allowSamePath: false);

    public static bool IsSameOrWithinRoot(string rootPath, string candidatePath) =>
        IsRelativeToRoot(rootPath, candidatePath, allowSamePath: true);

    private static bool IsRelativeToRoot(string rootPath, string candidatePath, bool allowSamePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var fullRoot = Path.GetFullPath(rootPath);
        var fullCandidate = Path.GetFullPath(candidatePath);
        var relative = Path.GetRelativePath(fullRoot, fullCandidate);

        if (string.IsNullOrEmpty(relative))
        {
            return false;
        }

        if (relative == ".")
        {
            return allowSamePath;
        }

        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}
