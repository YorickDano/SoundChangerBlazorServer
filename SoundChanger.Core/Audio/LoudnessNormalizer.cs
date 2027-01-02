using System.Diagnostics;
using System.Globalization;
using System.Text;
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
    private const int MaxStderrTailChars = ProcessTree.MaxStderrCaptureChars;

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
        /// Builds the FFmpeg second-pass linear <c>loudnorm</c> audio filter chain, optionally
        /// followed by a fine manual volume multiplier (soft-limited when boosting above 1.0x).
        /// </summary>
        public string BuildPass2Filter(double postGainVolume = AudioRanges.DefaultVolume)
        {
            var filter = string.Create(
                CultureInfo.InvariantCulture,
                $"loudnorm=I={TargetIntegratedLufs:0.#}:TP={TargetTruePeakDb:0.#}:LRA={TargetLra:0.#}"
                + $":measured_I={InputI:0.##}:measured_LRA={InputLra:0.##}:measured_TP={InputTp:0.##}"
                + $":measured_thresh={InputThresh:0.##}:offset={TargetOffset:0.##}:linear=true:print_format=none");

            if (AudioRanges.IsNeutralFactor(postGainVolume))
            {
                return filter;
            }

            var gain = Math.Clamp(postGainVolume, AudioRanges.MinVolume, AudioRanges.MaxVolume);
            filter += string.Create(CultureInfo.InvariantCulture, $",volume={gain:0.##}");

            if (gain > 1.0)
            {
                filter += ",alimiter=limit=0.99:attack=5:release=50:level=false";
            }

            return filter;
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

        var stderrTask = DrainTailBoundedAsync(process.StandardError, MaxStderrTailChars);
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
            ProcessTree.TryKill(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Preserve the original failure or cancellation.
            }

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
                || inputTp < -120.0 || inputTp > 30.0
                || inputLra < 0.0 || inputLra > 100.0
                || inputThresh < -120.0 || inputThresh > 20.0
                || targetOffset < -50.0 || targetOffset > 50.0)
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

    /// <summary>
    /// Drains <paramref name="reader"/> while keeping only the last <paramref name="maxChars"/>
    /// characters so FFmpeg's trailing <c>loudnorm</c> JSON block is never truncated by earlier log lines.
    /// </summary>
    private static async Task<string> DrainTailBoundedAsync(StreamReader reader, int maxChars)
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
}
