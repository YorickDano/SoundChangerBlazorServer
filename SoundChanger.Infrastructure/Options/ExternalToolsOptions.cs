namespace SoundChanger.Infrastructure.Options;

/// <summary>
/// Optional cross-platform directory override for locating external CLI tools (ffmpeg, ffprobe, yt-dlp).
/// Leave <see cref="BinaryFolder"/> empty to resolve tools from the system PATH identically on Windows and Linux.
/// </summary>
public sealed class ExternalToolsOptions
{
    public const string SectionName = "ExternalTools";

    public string? BinaryFolder { get; init; }

    public ExternalToolsOptions Resolve(string contentRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);

        return new ExternalToolsOptions
        {
            BinaryFolder = string.IsNullOrWhiteSpace(BinaryFolder)
                ? null
                : Path.GetFullPath(BinaryFolder.Trim(), contentRootPath)
        };
    }

    /// <summary>
    /// Resolves <paramref name="toolName"/> to <c>&lt;BinaryFolder&gt;/&lt;toolName&gt;</c>
    /// (with <c>.exe</c> on Windows), or the bare platform executable name (resolved from PATH)
    /// when <see cref="BinaryFolder"/> is unset.
    /// </summary>
    public string ToolPath(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        var fileName = OperatingSystem.IsWindows() ? toolName + ".exe" : toolName;
        return string.IsNullOrWhiteSpace(BinaryFolder)
            ? fileName
            : Path.Combine(BinaryFolder.Trim(), fileName);
    }

    internal static bool IsExplicitPath(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (Path.IsPathRooted(value)
            || value.Contains(Path.DirectorySeparatorChar)
            || value.Contains(Path.AltDirectorySeparatorChar));
}
