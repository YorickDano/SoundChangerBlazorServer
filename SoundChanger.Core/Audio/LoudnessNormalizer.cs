using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FFMpegCore;
using NAudio.Wave;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Two-pass EBU R128 loudness measurement and filter construction backed by FFmpeg's
/// <c>loudnorm</c> filter. Streams floating-point PCM over stdin with zero temporary files.
/// </summary>
internal static class LoudnessNormalizer
{
    public const double TargetIntegratedLufs = -14.0;
    public const double TargetTruePeakDb = -1.5;
    public const double TargetLra = 11.0;

    private const double MinMeasurableLufs = -70.0;
    private const double MinLinearGain = 0.01;
    private const double MaxLinearGain = 32.0;

    private static readonly string Pass1Filter = string.Create(
        CultureInfo.InvariantCulture,
        $"loudnorm=I={TargetIntegratedLufs:0.#}:TP={TargetTruePeakDb:0.#}:LRA={TargetLra:0.#}:print_format=json");

    internal readonly record struct LoudnessMeasurement(
        double InputI,
        double InputTp,
        double InputLra,
        double InputThresh,
        double TargetOffset)
    {
        /// <summary>
        /// Builds the FFmpeg second-pass linear <c>loudnorm</c> audio filter chain, clamping
        /// measured values to FFmpeg's accepted bounds so hot/clipped inputs (e.g. &gt; 0 LUFS)
        /// never fail Pass 2, optionally followed by a fine manual volume multiplier (0–2x).
        /// </summary>
        public string BuildPass2Filter(double postGainVolume = AudioRanges.DefaultVolume)
        {
            var measuredI = Math.Clamp(InputI, -99.0, 0.0);
            var measuredLra = Math.Clamp(InputLra, 0.0, 99.0);
            var measuredTp = Math.Clamp(InputTp, -99.0, 99.0);
            var measuredThresh = Math.Clamp(InputThresh, -99.0, 0.0);
            var offset = Math.Clamp(TargetOffset, -99.0, 99.0);

            var filter = string.Create(
                CultureInfo.InvariantCulture,
                $"loudnorm=I={TargetIntegratedLufs:0.#}:TP={TargetTruePeakDb:0.#}:LRA={TargetLra:0.#}"
                + $":measured_I={measuredI:0.##}:measured_LRA={measuredLra:0.##}:measured_TP={measuredTp:0.##}"
                + $":measured_thresh={measuredThresh:0.##}:offset={offset:0.##}:linear=true:print_format=none");

            var gain = Math.Clamp(postGainVolume, AudioRanges.MinVolume, AudioRanges.MaxNormalizedVolume);
            if (AudioRanges.IsNeutralFactor(gain))
            {
                return filter;
            }

            filter += string.Create(CultureInfo.InvariantCulture, $",volume={gain:0.##}");
            if (gain > 1.0)
            {
                filter += ",alimiter=limit=0.99:attack=5:release=50:level=false";
            }

            return filter;
        }

        /// <summary>
        /// Linear gain multiplier bringing <see cref="InputI"/> to <see cref="TargetIntegratedLufs"/>,
        /// used when replaying a historical normalized edit before subsequent edits (such as a Cut).
        /// </summary>
        public float ComputeLinearGainFactor()
        {
            var gainDb = TargetIntegratedLufs - InputI;
            return (float)Math.Clamp(Math.Pow(10.0, gainDb / 20.0), MinLinearGain, MaxLinearGain);
        }
    }

    /// <summary>
    /// Streams <paramref name="source"/> through FFmpeg's analysis pass (<c>-f null -</c>) and returns
    /// measured loudness values, or <see langword="null"/> when the signal is effectively silent.
    /// </summary>
    public static async Task<LoudnessMeasurement?> MeasureAsync(
        ISampleProvider source,
        TimeSpan maxOutputDuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        var pipeSource = new SampleProviderPipeSource(source);
        var durationCapSeconds = Math.Max(1.0, maxOutputDuration.TotalSeconds + MediaProbe.FfmpegCapMarginSeconds);
        var startInfo = CreatePass1StartInfo(source.WaveFormat, durationCapSeconds);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Could not start FFmpeg loudness analysis process.");
        }

        using var ctRegistration = cancellationToken.Register(static state =>
        {
            ProcessTree.TryKill((Process)state!);
        }, process);

        var stderrTask = ProcessTree.DrainTailBoundedAsync(process.StandardError);
        try
        {
            try
            {
                await pipeSource.WriteAsync(process.StandardInput.BaseStream, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // Process already closed stdin.
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"FFmpeg loudness analysis failed (exit {process.ExitCode}, stderr: {LogRedaction.Summarize(stderr)})");
            }

            return TryParseMeasurement(stderr);
        }
        catch
        {
            await ProcessTree.KillAndWaitBestEffortAsync(process).ConfigureAwait(false);
            throw;
        }
    }

    internal static LoudnessMeasurement? TryParseMeasurement(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return null;
        }

        var jsonEnd = stderr.LastIndexOf('}');
        if (jsonEnd < 0)
        {
            return null;
        }

        var jsonStart = stderr.LastIndexOf('{', jsonEnd);
        if (jsonStart < 0)
        {
            return null;
        }

        var jsonSlice = stderr.AsSpan(jsonStart, jsonEnd - jsonStart + 1);
        try
        {
            using var doc = JsonDocument.Parse(jsonSlice.ToString());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!TryReadFinite(root, "input_i", out var inputI)
                || !TryReadFinite(root, "input_tp", out var inputTp)
                || !TryReadFinite(root, "input_lra", out var inputLra)
                || !TryReadFinite(root, "input_thresh", out var inputThresh)
                || !TryReadFinite(root, "target_offset", out var targetOffset))
            {
                return null;
            }

            if (inputI < MinMeasurableLufs || inputI > 20.0
                || inputTp < -99.0 || inputTp > 99.0
                || inputLra < 0.0 || inputLra > 99.0
                || inputThresh < -99.0 || inputThresh > 20.0
                || targetOffset < -99.0 || targetOffset > 99.0)
            {
                return null;
            }

            return new LoudnessMeasurement(inputI, inputTp, inputLra, inputThresh, targetOffset);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryReadFinite(JsonElement root, string propertyName, out double value)
    {
        value = 0;
        if (!root.TryGetProperty(propertyName, out var prop))
        {
            return false;
        }

        var parsed = prop.ValueKind switch
        {
            JsonValueKind.Number => prop.TryGetDouble(out value),
            JsonValueKind.String => double.TryParse(
                prop.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value),
            _ => false
        };

        return parsed && double.IsFinite(value);
    }

    private static ProcessStartInfo CreatePass1StartInfo(WaveFormat format, double durationCapSeconds)
    {
        var ffmpegPath = GlobalFFOptions.GetFFMpegBinaryPath(GlobalFFOptions.Current);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("info");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("f32le");
        startInfo.ArgumentList.Add("-ar");
        startInfo.ArgumentList.Add(format.SampleRate.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add(format.Channels.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("pipe:0");
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-af");
        startInfo.ArgumentList.Add(Pass1Filter);
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(durationCapSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("null");
        startInfo.ArgumentList.Add("-");
        return startInfo;
    }
}
