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
    private const int Pcm16BytesPerSample = 2;
    private const int WavHeaderBytes = 44;
    private const int FlacHeaderBytes = 8192;

    public static long EstimateBytes(
        TimeSpan duration,
        AudioOutputFormat format,
        int mp3BitrateKbps = AudioRanges.DefaultMp3BitrateKbps,
        double quality = AudioRanges.DefaultQuality,
        int? sampleRateHz = null,
        int? channels = null,
        CoverArt? cover = null)
    {
        var seconds = Math.Max(0, duration.TotalSeconds);

        var pictureBytes = EstimateCoverBytes(format, cover);

        if (format.IsLossy())
        {
            var bitrate = AudioRanges.ResolveEffectiveBitrateKbps(format, mp3BitrateKbps, sampleRateHz, channels, quality);
            if (format == AudioOutputFormat.M4a)
            {
                var rate = AudioRanges.ResolveOutputSampleRate(
                    FfmpegProcessHelper.ClampInternalSampleRate(sampleRateHz) ?? AssumedSampleRateHz, quality);
                rate = FfmpegProcessHelper.ResolveMp3SampleRate(rate) ?? rate;
                var channelCount = FfmpegProcessHelper.ClampInternalChannels(channels);
                var payloadBps = Math.Min(bitrate * 1000, AudioRanges.AacPayloadLimitBps(rate, channelCount));
                // Allow for the final partial frame, encoder priming and the MP4 sample size table.
                var frames = (long)Math.Ceiling(seconds * rate / 1024) + 2;
                return (long)Math.Ceiling(frames * 1024d * payloadBps / rate / 8) + frames * 4 + 4096 + pictureBytes;
            }

            return (long)(seconds * bitrate * 1000 / 8) + pictureBytes;
        }

        var sourceRate = FfmpegProcessHelper.ClampInternalSampleRate(sampleRateHz) ?? AssumedSampleRateHz;
        var effectiveSampleRate = AudioRanges.ResolveOutputSampleRate(sourceRate, quality);

        var effectiveChannels = FfmpegProcessHelper.ClampInternalChannels(channels);
        var headerBytes = format == AudioOutputFormat.Flac ? FlacHeaderBytes : WavHeaderBytes;
        return (long)(seconds * effectiveSampleRate * effectiveChannels * Pcm16BytesPerSample) + headerBytes + pictureBytes;
    }

    private static long EstimateCoverBytes(AudioOutputFormat format, CoverArt? cover)
    {
        if (cover is null || format == AudioOutputFormat.Wav)
        {
            return 0;
        }

        // Opus stores METADATA_BLOCK_PICTURE as base64 in VorbisComment (~4/3 expansion).
        var payloadBytes = format == AudioOutputFormat.Opus
            ? ((long)cover.Jpeg.Length * 4 + 2) / 3
            : cover.Jpeg.Length;
        return payloadBytes + 4096;
    }

    public static void EnsureOutputSizeAllowed(long estimatedBytes, AudioOutputFormat format)
    {
        if (format == AudioOutputFormat.Wav && estimatedBytes > MaxSafeWavBytes)
        {
            throw UserFacingException.WavTooLarge(MaxSafeWavBytes);
        }
    }
}
