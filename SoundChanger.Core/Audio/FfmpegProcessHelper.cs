using System.Diagnostics;
using System.Globalization;
using System.Text;
using FFMpegCore;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Shared internal FFmpeg process construction, bounded duration/byte cap math,
/// channel/sample-rate clamping, and process cleanup helpers used across
/// <see cref="MediaProbe"/>, <see cref="FfmpegPcmReader"/>, and <see cref="AudioProcessor"/>.
/// </summary>
internal static class FfmpegProcessHelper
{
    public const int MaxStderrCaptureChars = 16_384;

    public static int ClampInternalChannels(int? channels) =>
        channels is > 0
            ? Math.Clamp(channels.Value, 1, MediaProbe.MaxInternalChannels)
            : MediaProbe.MaxInternalChannels;

    public static int? ClampInternalSampleRate(int? sampleRateHz) =>
        sampleRateHz is > 0
            ? Math.Clamp(sampleRateHz.Value, MediaProbe.MinInternalSampleRateHz, MediaProbe.MaxInternalSampleRateHz)
            : null;

    /// <summary>
    /// Computes an FFmpeg <c>-t</c> cap slightly above the permitted deviation / maxDuration
    /// threshold so forged headers emit enough frames to trip rejection instead of silently
    /// truncating, while still preventing unbounded multi-hour decoding/encoding.
    /// </summary>
    public static double ComputeBoundedDurationCapSeconds(
        TimeSpan? expectedDuration,
        TimeSpan? maxDuration,
        TimeSpan fallbackMaxDuration)
    {
        double? cap = null;

        if (expectedDuration is { } expected && expected > TimeSpan.Zero)
        {
            cap = expected.TotalSeconds * (1.0 + MediaProbe.MaxDurationDeviationRatio)
                + MediaProbe.MinDurationToleranceSeconds + 0.5;
        }

        var effectiveMax = maxDuration is { } max && max > TimeSpan.Zero
            ? max
            : fallbackMaxDuration;
        var hardCap = effectiveMax.TotalSeconds + MediaProbe.MinDurationToleranceSeconds + 0.5;

        cap = cap.HasValue ? Math.Min(cap.Value, hardCap) : hardCap;
        return Math.Max(0.5, cap.Value);
    }

    public static ProcessStartInfo CreateHardenedInputStartInfo(
        string inputPath,
        TimeSpan? startOffset = null)
    {
        var ffmpegPath = GlobalFFOptions.GetFFMpegBinaryPath(GlobalFFOptions.Current);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");

        foreach (var arg in MediaProbe.SafeInputArguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (startOffset is { } offset && offset > TimeSpan.Zero)
        {
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(offset.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        }

        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(inputPath);
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:a:0");

        return startInfo;
    }

    public static void TryKillProcessTree(Process process)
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
            while (true)
            {
                var read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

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

/// <summary>
/// Optional resource limits and cached metadata passed to <see cref="AudioProcessor"/>
/// rendering methods so input/output duration, byte ceilings, and pre-probed metadata
/// travel together without parameter clumps.
/// </summary>
public readonly record struct AudioProcessingOptions(
    TimeSpan? MaxInputDuration = null,
    TimeSpan? MaxOutputDuration = null,
    long? MaxOutputBytes = null,
    AudioMediaInfo? KnownSourceInfo = null);
