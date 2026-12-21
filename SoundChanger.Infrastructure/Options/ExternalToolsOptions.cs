namespace SoundChanger.Infrastructure.Options;

/// <summary>
/// Optional cross-platform overrides for locating external CLI tools (ffmpeg, ffprobe, yt-dlp).
/// Leave values empty to resolve tools from the system PATH identically on Windows and Linux.
/// </summary>
public sealed class ExternalToolsOptions
{
    public const string SectionName = "ExternalTools";

    public string? BinaryFolder { get; init; }

    public string? YtDlpPath { get; init; }

    public string? FFmpegPath { get; init; }

    public ExternalToolsOptions Resolve(string contentRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);

        return new ExternalToolsOptions
        {
            BinaryFolder = string.IsNullOrWhiteSpace(BinaryFolder)
                ? null
                : Path.GetFullPath(BinaryFolder.Trim(), contentRootPath),
            YtDlpPath = ResolveExecutableOrPath(YtDlpPath, contentRootPath),
            FFmpegPath = ResolveExecutableOrPath(FFmpegPath, contentRootPath)
        };
    }

    public string ResolveYtDlpPath(string defaultBinaryName) =>
        ResolveToolPath(YtDlpPath, defaultBinaryName);

    public string ResolveFFmpegPath(string defaultBinaryName)
    {
        var resolved = ResolveToolPath(FFmpegPath, defaultBinaryName);
        return Directory.Exists(resolved)
            ? Path.Combine(resolved, defaultBinaryName)
            : resolved;
    }

    public string ResolveFFprobePath(string defaultBinaryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBinaryName);

        var folder = GetFFmpegBinaryFolder();
        return string.IsNullOrWhiteSpace(folder)
            ? defaultBinaryName
            : Path.Combine(folder, defaultBinaryName);
    }

    public string? GetFFmpegBinaryFolder()
    {
        if (!string.IsNullOrWhiteSpace(FFmpegPath))
        {
            var trimmed = FFmpegPath.Trim();
            if (Directory.Exists(trimmed))
            {
                return trimmed;
            }

            if (IsExplicitPath(trimmed))
            {
                var directory = Path.GetDirectoryName(trimmed);
                return string.IsNullOrWhiteSpace(directory) ? null : directory;
            }

            // A bare command name (e.g. "ffmpeg") explicitly overrides BinaryFolder to use PATH.
            return null;
        }

        return string.IsNullOrWhiteSpace(BinaryFolder) ? null : BinaryFolder.Trim();
    }

    internal static bool IsExplicitPath(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (Path.IsPathRooted(value)
            || value.Contains(Path.DirectorySeparatorChar)
            || value.Contains(Path.AltDirectorySeparatorChar));

    private string ResolveToolPath(string? explicitOverride, string defaultBinaryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBinaryName);

        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return explicitOverride.Trim();
        }

        var binaryFolder = BinaryFolder?.Trim();
        return string.IsNullOrWhiteSpace(binaryFolder)
            ? defaultBinaryName
            : Path.Combine(binaryFolder, defaultBinaryName);
    }

    private static string? ResolveExecutableOrPath(string? value, string contentRootPath)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return IsExplicitPath(trimmed)
            ? Path.GetFullPath(trimmed, contentRootPath)
            : trimmed;
    }
}
