using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Conservative upper-bound size estimates used for quota pre-checks before
/// starting expensive renders. Actual sizes are verified after the write.
/// </summary>
public static class AudioSizeEstimator
{
    /// <summary>
    /// Standard RIFF WAV headers use an unsigned 32-bit chunk size (4 GiB ceiling).
    /// Reject projected WAV outputs above 3,800 MiB (~3.71 GiB) so <see cref="NAudio.Wave.WaveFileWriter"/>
    /// never fails mid-render after writing gigabytes of PCM.
    /// </summary>
    public const long MaxSafeWavBytes = 3_800L * 1024 * 1024;

    private const int AssumedSampleRateHz = 48_000;
    private const int AssumedChannels = 2;
    private const int Pcm16BytesPerSample = 2;
    private const int WavHeaderBytes = 44;

    public static long EstimateBytes(
        TimeSpan duration,
        AudioOutputFormat format,
        int mp3BitrateKbps = AudioProcessor.DefaultMp3BitrateKbps,
        double quality = 1.0,
        int? sampleRateHz = null,
        int? channels = null)
    {
        var seconds = Math.Max(0, duration.TotalSeconds);

        if (format == AudioOutputFormat.Mp3)
        {
            var bitrate = Math.Clamp(mp3BitrateKbps, AudioProcessor.MinMp3BitrateKbps, AudioProcessor.MaxMp3BitrateKbps);
            return (long)(seconds * bitrate * 1000 / 8);
        }

        var sourceRate = sampleRateHz is > 0 ? sampleRateHz.Value : AssumedSampleRateHz;
        var clampedQuality = Math.Clamp(quality, AudioProcessor.MinQuality, AudioProcessor.MaxQuality);
        var effectiveSampleRate = sourceRate;
        if (clampedQuality < 0.999)
        {
            var rawTargetRate = (int)Math.Round(sourceRate * clampedQuality);
            var snapped = AudioProcessor.SnapToMpegSampleRate(rawTargetRate, sourceRate);
            if (snapped >= 8000 && snapped < sourceRate)
            {
                effectiveSampleRate = snapped;
            }
        }

        var effectiveChannels = channels is > 0 ? channels.Value : AssumedChannels;
        return (long)(seconds * effectiveSampleRate * effectiveChannels * Pcm16BytesPerSample) + WavHeaderBytes;
    }

    public static void EnsureOutputSizeAllowed(long estimatedBytes, AudioOutputFormat format)
    {
        if (format == AudioOutputFormat.Wav && estimatedBytes > MaxSafeWavBytes)
        {
            throw AudioLimitExceededException.WavTooLarge(MaxSafeWavBytes);
        }
    }
}
