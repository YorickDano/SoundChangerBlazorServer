using Microsoft.Extensions.Logging;
using SoundChanger.Core.Options;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Non-blocking startup probe that verifies ffmpeg, ffprobe, and yt-dlp are discoverable
/// via the configured <see cref="ExternalToolsOptions"/> or the system PATH.
/// </summary>
public static class ExternalToolsStartupCheck
{
    private static readonly string[] WindowsFallbackExtensions = [".EXE", ".CMD", ".BAT"];

    public static void LogMissingTools(ExternalToolsOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        var missing = FindMissingTools(options);
        if (missing.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "External audio tools not found: {MissingTools}. Audio conversion/MP3 decoding or YouTube downloads may fail until they are installed on PATH (Windows: 'winget install Gyan.FFmpeg yt-dlp.yt-dlp'; Linux: 'apt install ffmpeg' and yt-dlp) or configured under ExternalTools:BinaryFolder.",
            string.Join(", ", missing));
    }

    public static IReadOnlyList<string> FindMissingTools(
        ExternalToolsOptions options,
        string? pathEnv = null,
        string? pathExtEnv = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var searchDirs = SplitPathEntries(pathEnv ?? Environment.GetEnvironmentVariable("PATH"));
        var extensions = ParsePathExtensions(pathExtEnv ?? Environment.GetEnvironmentVariable("PATHEXT"));
        var targets = new (string Name, string Target)[]
        {
            ("ffmpeg", options.ResolveFFmpegPath("ffmpeg")),
            ("ffprobe", options.ResolveFFprobePath("ffprobe")),
            ("yt-dlp", options.ResolveYtDlpPath("yt-dlp"))
        };

        var missing = new List<string>(targets.Length);
        foreach (var (name, target) in targets)
        {
            if (!IsToolAvailable(target, searchDirs, extensions))
            {
                missing.Add(name);
            }
        }

        return missing;
    }

    private static bool IsToolAvailable(string target, string[] searchDirs, string[] extensions)
    {
        if (ExternalToolsOptions.HasPathSegment(target))
        {
            return ExistsAtPath(target, extensions);
        }

        foreach (var dir in searchDirs)
        {
            if (!string.IsNullOrWhiteSpace(dir)
                && Directory.Exists(dir)
                && ExistsAtPath(Path.Combine(dir, target), extensions))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ExistsAtPath(string candidatePath, string[] extensions)
    {
        if (File.Exists(candidatePath))
        {
            return true;
        }

        foreach (var ext in extensions)
        {
            if (File.Exists(candidatePath + ext))
            {
                return true;
            }

            var lowerExt = ext.ToLowerInvariant();
            if (!string.Equals(lowerExt, ext, StringComparison.Ordinal) && File.Exists(candidatePath + lowerExt))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] SplitPathEntries(string? pathEnv)
    {
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return [];
        }

        return pathEnv
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Trim('"'))
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .ToArray();
    }

    private static string[] ParsePathExtensions(string? pathExtEnv)
    {
        if (!string.IsNullOrWhiteSpace(pathExtEnv))
        {
            return pathExtEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return Path.DirectorySeparatorChar == '\\' ? WindowsFallbackExtensions : [];
    }
}
