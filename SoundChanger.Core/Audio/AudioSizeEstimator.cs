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
    /// Reject projected WAV outputs above 3.8 GiB so <see cref="NAudio.Wave.WaveFileWriter"/>
    /// never fails mid-render after writing gigabytes of PCM.
    /// </summary>
    public const long MaxSafeWavBytes = 3_800L * 1024 * 1024;

    private const int AssumedSampleRate = 48_000;
    private const int AssumedChannels = 2;
    private const int BytesPerSample = 2;
    private const int WavHeaderBytes = 44;

    public static long EstimateBytes(
        TimeSpan duration,
        AudioOutputFormat format,
        int mp3Bitrate = AudioProcessor.DefaultMp3Bitrate,
        double quality = 1.0,
        int? sampleRate = null,
        int? channels = null)
    {
        var seconds = Math.Max(0, duration.TotalSeconds);

        if (format == AudioOutputFormat.Mp3)
        {
            var bitrate = Math.Clamp(mp3Bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate);
            return (long)(seconds * bitrate * 1000 / 8);
        }

        var effectiveSampleRate = (sampleRate is > 0 ? sampleRate.Value : AssumedSampleRate)
            * Math.Clamp(quality, AudioProcessor.MinQuality, AudioProcessor.MaxQuality);
        var effectiveChannels = channels is > 0 ? channels.Value : AssumedChannels;
        return (long)(seconds * effectiveSampleRate * effectiveChannels * BytesPerSample) + WavHeaderBytes;
    }

    public static void EnsureWavSizeAllowed(long estimatedBytes, AudioOutputFormat format)
    {
        if (format == AudioOutputFormat.Wav && estimatedBytes > MaxSafeWavBytes)
        {
            throw AudioLimitExceededException.WavTooLarge(MaxSafeWavBytes);
        }
    }
}
