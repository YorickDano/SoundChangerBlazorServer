using System.Diagnostics;
using System.Text;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Process-tree termination and bounded output-draining helpers shared across
/// FFmpeg and yt-dlp child-process runners.
/// </summary>
public static class ProcessTree
{
    public const int MaxStderrCaptureChars = 16_384;

    public static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have exited concurrently.
        }
    }

    public static async Task<string> DrainBoundedAsync(
        StreamReader reader,
        int maxChars = MaxStderrCaptureChars)
    {
        var buffer = new char[1024];
        var captured = new StringBuilder(Math.Min(maxChars, 1024));

        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                var remaining = maxChars - captured.Length;
                if (remaining > 0)
                {
                    captured.Append(buffer, 0, Math.Min(read, remaining));
                }
            }
        }
        catch
        {
            // Ignore stream teardown errors when process is terminated.
        }

        return captured.ToString();
    }
}
