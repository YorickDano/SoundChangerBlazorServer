namespace SoundChanger.Core.Utils;

/// <summary>
/// Matches the host filesystem's case-sensitivity semantics (case-insensitive on Windows
/// NTFS, case-sensitive on Linux ext4) so path containment checks and file reservation sets
/// stay accurate and secure on every OS.
/// </summary>
public static class FileSystemPathComparison
{
    public static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static StringComparison Comparison { get; } = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}
