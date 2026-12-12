namespace SoundChanger.Core.Utils;

public static class WorkspacePathGuard
{
    public static bool IsWithinRoot(string rootPath, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var fullRoot = Path.GetFullPath(rootPath);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidatePath);

        return fullCandidate.StartsWith(rootWithSep, FileSystemPathComparison.Comparison);
    }
}
