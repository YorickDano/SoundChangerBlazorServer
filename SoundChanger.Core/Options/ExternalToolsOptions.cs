namespace SoundChanger.Core.Options;

/// <summary>
/// Optional cross-platform overrides for locating external CLI tools (ffmpeg, ffprobe, yt-dlp).
/// Leave values empty to resolve tools from the system PATH identically on Windows and Linux.
/// </summary>
public sealed class ExternalToolsOptions
{
    public const string SectionName = "ExternalTools";

    /// <summary>
    /// Optional directory containing ffmpeg, ffprobe, and yt-dlp executables.
    /// Relative paths are resolved against the application's content root.
    /// </summary>
    public string? BinaryFolder { get; init; }

    /// <summary>
    /// Optional explicit path or command name for the yt-dlp executable.
    /// Overrides <see cref="BinaryFolder"/> when set.
    /// </summary>
    public string? YtDlpPath { get; init; }

    /// <summary>
    /// Optional explicit path or command name for the ffmpeg executable (or its directory).
    /// Overrides <see cref="BinaryFolder"/> when set.
    /// </summary>
    public string? FFmpegPath { get; init; }

    /// <summary>
    /// Returns a normalized copy with relative paths resolved against <paramref name="contentRootPath"/>
    /// while preserving bare command names (e.g. "ffmpeg", "yt-dlp") for PATH lookup.
    /// </summary>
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

    /// <summary>
    /// Resolves the yt-dlp executable path using <see cref="YtDlpPath"/>, then
    /// <see cref="BinaryFolder"/>, then <paramref name="defaultBinaryName"/> (resolved from PATH).
    /// </summary>
    public string ResolveYtDlpPath(string defaultBinaryName) =>
        ResolveToolPath(YtDlpPath, defaultBinaryName);

    /// <summary>
    /// Resolves the ffmpeg executable path using <see cref="FFmpegPath"/>, then
    /// <see cref="BinaryFolder"/>, then <paramref name="defaultBinaryName"/> (resolved from PATH).
    /// If <see cref="FFmpegPath"/> points to an existing directory, <paramref name="defaultBinaryName"/>
    /// is combined with that directory.
    /// </summary>
    public string ResolveFFmpegPath(string defaultBinaryName)
    {
        var resolved = ResolveToolPath(FFmpegPath, defaultBinaryName);
        return Directory.Exists(resolved)
            ? Path.Combine(resolved, defaultBinaryName)
            : resolved;
    }

    /// <summary>
    /// Resolves the ffprobe executable path using <see cref="GetFFmpegBinaryFolder"/>
    /// or <paramref name="defaultBinaryName"/> (resolved from PATH).
    /// </summary>
    public string ResolveFFprobePath(string defaultBinaryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBinaryName);

        var folder = GetFFmpegBinaryFolder();
        return string.IsNullOrWhiteSpace(folder)
            ? defaultBinaryName
            : Path.Combine(folder, defaultBinaryName);
    }

    /// <summary>
    /// Returns the directory to configure FFMpegCore with, or <see langword="null"/>
    /// when FFMpegCore should resolve ffmpeg/ffprobe from the system PATH.
    /// </summary>
    public string? GetFFmpegBinaryFolder()
    {
        if (!string.IsNullOrWhiteSpace(FFmpegPath))
        {
            var trimmed = FFmpegPath.Trim();
            if (Directory.Exists(trimmed))
            {
                return trimmed;
            }

            if (HasPathSegment(trimmed))
            {
                var directory = Path.GetDirectoryName(trimmed);
                return string.IsNullOrWhiteSpace(directory) ? null : directory;
            }

            // A bare command name (e.g. "ffmpeg") explicitly overrides BinaryFolder to use PATH.
            return null;
        }

        return string.IsNullOrWhiteSpace(BinaryFolder) ? null : BinaryFolder.Trim();
    }

    public static bool HasPathSegment(string value) =>
        Path.IsPathRooted(value)
        || value.Contains(Path.DirectorySeparatorChar)
        || value.Contains(Path.AltDirectorySeparatorChar);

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
        return HasPathSegment(trimmed)
            ? Path.GetFullPath(trimmed, contentRootPath)
            : trimmed;
    }
}
