using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Produces non-reversible, log-injection-safe summaries of user-supplied strings
/// (such as search queries, filenames, and emails) for diagnostic logging.
/// </summary>
public static partial class LogRedaction
{
    public const int MaxExternalOutputChars = 2048;

    public static string Summarize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "empty";
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        var hashPrefix = Convert.ToHexStringLower(hash[..4]);
        return $"len={value.Length},sha256={hashPrefix}";
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.NonBacktracking)]
    private static partial Regex AnsiEscape();

    public static string ScrubPaths(string? text, params string?[] paths)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var name = Path.GetFileName(path);
            var replacement = $"<file {Summarize(name)}>";
            text = ReplacePath(text, path, replacement, comparison);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && directory != Path.GetPathRoot(path))
            {
                text = ReplacePath(text, directory, "<dir>", comparison);
            }

            if (name.Length > 0)
            {
                text = text.Replace(name, replacement, comparison);
            }
        }

        return text;
    }

    private static string ReplacePath(string text, string path, string replacement, StringComparison comparison)
    {
        text = text.Replace(path, replacement, comparison);
        // FFmpeg can use forward slashes even for Windows paths.
        return OperatingSystem.IsWindows() && path.Contains('\\')
            ? text.Replace(path.Replace('\\', '/'), replacement, comparison)
            : text;
    }

    public static string SanitizeExternalOutput(string? text, int maxChars = MaxExternalOutputChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        if (string.IsNullOrEmpty(text) || maxChars == 0)
        {
            return string.Empty;
        }

        var clean = AnsiEscape().Replace(text, string.Empty);
        var length = clean.Length > maxChars ? maxChars - 1 : clean.Length;
        var result = new StringBuilder(Math.Min(clean.Length, maxChars));
        foreach (var ch in clean.AsSpan(0, length))
        {
            result.Append(char.IsControl(ch) || ch is '\u2028' or '\u2029' ? ' ' : ch);
        }

        return length < clean.Length ? result.Append('…').ToString() : result.ToString();
    }

    // Without a known set of paths to scrub, messages can contain arbitrary browser
    // input, user identifiers or credentials. Keep a stable fingerprint only.
    public static string DescribeException(Exception ex) =>
        $"{ex.GetType().Name}: {Summarize(SanitizeExternalOutput(ex.Message))}";

    public static string DescribeException(Exception ex, params string?[] paths) =>
        $"{ex.GetType().Name}: {SanitizeExternalOutput(ScrubPaths(ex.Message, paths))}";
}
