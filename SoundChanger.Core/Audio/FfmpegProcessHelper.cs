using System.Diagnostics;
using System.Globalization;
using FFMpegCore;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Shared internal FFmpeg process construction, bounded duration/byte cap math,
/// channel/sample-rate clamping, and process cleanup helpers used across
/// <see cref="MediaProbe"/>, <see cref="FfmpegPcmReader"/>, and <see cref="AudioProcessor"/>.
/// </summary>
internal static class FfmpegProcessHelper
{
    /// <summary>Valid MPEG-1 / MPEG-2 / MPEG-2.5 Layer III sample rates, descending.</summary>
    private static readonly int[] MpegSampleRates = [48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];

    public static int ClampInternalChannels(int? channels) =>
        channels is > 0
            ? Math.Clamp(channels.Value, 1, MediaProbe.MaxInternalChannels)
            : MediaProbe.MaxInternalChannels;

    public static int? ClampInternalSampleRate(int? sampleRateHz) =>
        sampleRateHz is > 0
            ? Math.Clamp(sampleRateHz.Value, MediaProbe.MinInternalSampleRateHz, MediaProbe.MaxInternalSampleRateHz)
            : null;

    /// <summary>
    /// Snaps a scaled target sample rate to the nearest valid MPEG Layer III rate
    /// (at or below <paramref name="sourceSampleRateHz"/>) so LAME never inserts an
    /// uncontrolled second resample stage.
    /// </summary>
    public static int SnapToMpegSampleRate(int targetSampleRateHz, int sourceSampleRateHz)
    {
        var ceiling = Math.Max(MediaProbe.MinInternalSampleRateHz, sourceSampleRateHz);
        var clamped = Math.Clamp(targetSampleRateHz, MediaProbe.MinInternalSampleRateHz, ceiling);

        var best = MediaProbe.MinInternalSampleRateHz;
        var bestDistance = int.MaxValue;

        foreach (var candidate in MpegSampleRates)
        {
            if (candidate > ceiling)
            {
                continue;
            }

            var distance = Math.Abs(candidate - clamped);
            if (distance == 0)
            {
                return candidate;
            }

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>Clamps to the internal 8–48 kHz range and snaps down to a libmp3lame-supported MPEG rate (never upsamples within 8–48 kHz).</summary>
    public static int? ResolveMp3SampleRate(int? sampleRateHz) =>
        ClampInternalSampleRate(sampleRateHz) is { } rate ? SnapToMpegSampleRate(rate, rate) : null;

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

    public static ProcessStartInfo CreateInputStartInfo(
        string inputPath,
        IReadOnlyList<string> inputArguments,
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

        foreach (var arg in inputArguments)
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
        return startInfo;
    }

    public static ProcessStartInfo CreateHardenedInputStartInfo(string inputPath, TimeSpan? startOffset = null)
    {
        var startInfo = CreateInputStartInfo(inputPath, MediaProbe.SafeInputArguments, startOffset);
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:a:0");

        return startInfo;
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
    AudioMediaInfo? KnownSourceInfo = null,
    CoverArt? Cover = null,
    TimeSpan? ExpectedOutputDuration = null,
    IProgress<AudioJobProgress>? Progress = null,
    ILogger? Logger = null);
