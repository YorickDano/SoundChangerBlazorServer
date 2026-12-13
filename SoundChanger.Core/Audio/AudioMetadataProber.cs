using System.Diagnostics;
using FFMpegCore;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Probes audio duration, sample rate, and channel count using FFProbe for compressed
/// formats and direct <see cref="AudioInput"/> decoding for uncompressed PCM/AIFF files.
/// </summary>
public static class AudioMetadataProber
{
    public static TimeSpan GetDuration(string path) => GetAudioInfo(path).Duration;

    public static AudioMediaInfo GetAudioInfo(string path)
    {
        ValidateExistingAudioFile(path);

        if (!AudioInput.IsDirectFormat(path))
        {
            try
            {
                if (TryExtractMediaInfo(FFProbe.Analyse(path), out var probed))
                {
                    return probed;
                }
            }
            catch
            {
                // Fall back to AudioInput when FFProbe is unavailable or cannot parse metadata.
            }
        }

        using var reader = AudioInput.Open(path);
        return new AudioMediaInfo(reader.TotalTime, reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
    }

    public static async Task<AudioMediaInfo> GetAudioInfoAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ValidateExistingAudioFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (!AudioInput.IsDirectFormat(path))
        {
            try
            {
                var mediaInfo = await FFProbe.AnalyseAsync(path, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (TryExtractMediaInfo(mediaInfo, out var probed))
                {
                    return probed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to cancellable AudioInput.OpenAsync when FFProbe is unavailable or cannot parse metadata.
            }
        }

        using var reader = await AudioInput.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        return new AudioMediaInfo(reader.TotalTime, reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
    }

    /// <summary>
    /// Probes audio metadata asynchronously and throws
    /// <see cref="UserFacingException.UnreadableAudio"/> when the file
    /// cannot be decoded or has zero duration (fail-closed).
    /// </summary>
    public static async Task<AudioMediaInfo> ProbeOrThrowAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        AudioMediaInfo info;
        try
        {
            info = await GetAudioInfoAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read audio metadata for '{path}': {ex.Message}");
            info = default;
        }

        if (info.Duration <= TimeSpan.Zero)
        {
            throw UserFacingException.UnreadableAudio();
        }

        return info;
    }

    /// <summary>
    /// Returns cached metadata when sufficient for size/duration checks, or
    /// probes the file via <see cref="ProbeOrThrowAsync"/> when
    /// duration or WAV format details are missing.
    /// </summary>
    public static Task<AudioMediaInfo> GetOrProbeAsync(
        string path,
        AudioMediaInfo cached,
        AudioOutputFormat outputFormat,
        CancellationToken cancellationToken = default)
    {
        var needsProbe = cached.Duration <= TimeSpan.Zero
            || (outputFormat == AudioOutputFormat.Wav && (cached.SampleRateHz <= 0 || cached.Channels <= 0));

        return needsProbe
            ? ProbeOrThrowAsync(path, cancellationToken)
            : Task.FromResult(cached);
    }

    private static void ValidateExistingAudioFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
        }
    }

    private static bool TryExtractMediaInfo(IMediaAnalysis mediaInfo, out AudioMediaInfo result)
    {
        if (mediaInfo.Duration > TimeSpan.Zero)
        {
            var stream = mediaInfo.PrimaryAudioStream;
            result = new AudioMediaInfo(
                mediaInfo.Duration,
                stream?.SampleRateHz ?? 0,
                stream?.Channels ?? 0);
            return true;
        }

        result = default;
        return false;
    }
}
