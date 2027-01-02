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

    /// <summary>
    /// Drains <paramref name="reader"/> while retaining only the last <paramref name="maxChars"/>
    /// characters so trailing structured output (such as FFmpeg's <c>loudnorm</c> JSON summary)
    /// is never truncated by earlier log lines.
    /// </summary>
    public static async Task<string> DrainTailBoundedAsync(
        StreamReader reader,
        int maxChars = MaxStderrCaptureChars)
    {
        var buffer = new char[1024];
        var tail = new StringBuilder(Math.Min(maxChars, 1024));

        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (read >= maxChars)
                {
                    tail.Clear();
                    tail.Append(buffer, read - maxChars, maxChars);
                    continue;
                }

                var overflow = (tail.Length + read) - maxChars;
                if (overflow > 0)
                {
                    tail.Remove(0, overflow);
                }

                tail.Append(buffer, 0, read);
            }
        }
        catch
        {
            // Ignore stream teardown errors when process is terminated.
        }

        return tail.ToString();
    }

    /// <summary>
    /// Kills <paramref name="process"/> and waits briefly for OS handles to close so staged files
    /// can be cleaned up without losing the caller's original exception.
    /// </summary>
    public static async Task KillAndWaitBestEffortAsync(Process process, TimeSpan? timeout = null)
    {
        TryKill(process);
        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the caller's original failure or cancellation.
        }
    }
}
