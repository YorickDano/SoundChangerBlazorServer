using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Output size estimates for encoding and workspace admission. Actual sizes
/// replace temporary reservations before registration.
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

    /// <summary>
    /// AAC targets an average. Reserve for full frames even when the requested rate is
    /// lower, so the encoder can use its bit reservoir without spending unreserved bytes.
    /// </summary>
    internal static long ReservationBytes(
        TimeSpan duration, AudioOutputFormat format, int mp3BitrateKbps,
        double quality = AudioRanges.DefaultQuality, int? sampleRateHz = null,
        int? channels = null, CoverArt? cover = null) =>
        format == AudioOutputFormat.M4a
            ? M4aBytes(duration, quality, sampleRateHz, channels, cover, targetKbps: null)
            : EstimateBytes(duration, format, mp3BitrateKbps, quality, sampleRateHz, channels, cover);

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

        if (format == AudioOutputFormat.M4a)
        {
            return M4aBytes(duration, quality, sampleRateHz, channels, cover,
                AudioRanges.ClampExportBitrate(format, mp3BitrateKbps));
        }

        var pictureBytes = EstimateCoverBytes(format, cover);

        if (format.IsLossy())
        {
            var bitrate = AudioRanges.ResolveEffectiveBitrateKbps(format, mp3BitrateKbps, sampleRateHz, channels, quality);
            return (long)(seconds * bitrate * 1000 / 8) + pictureBytes;
        }

        var sourceRate = FfmpegProcessHelper.ClampInternalSampleRate(sampleRateHz) ?? AssumedSampleRateHz;
        var effectiveSampleRate = AudioRanges.ResolveOutputSampleRate(sourceRate, quality);

        var effectiveChannels = FfmpegProcessHelper.ClampInternalChannels(channels);
        var headerBytes = format == AudioOutputFormat.Flac ? FlacHeaderBytes : WavHeaderBytes;
        return (long)(seconds * effectiveSampleRate * effectiveChannels * Pcm16BytesPerSample) + headerBytes + pictureBytes;
    }

    private static long M4aBytes(
        TimeSpan duration, double quality, int? sampleRateHz, int? channels, CoverArt? cover, int? targetKbps)
    {
        var rate = AudioRanges.ResolveOutputSampleRate(
            FfmpegProcessHelper.ClampInternalSampleRate(sampleRateHz) ?? AssumedSampleRateHz, quality);
        rate = FfmpegProcessHelper.ResolveOutputSampleRate(AudioOutputFormat.M4a, rate) ?? rate;
        var ceiling = AudioRanges.AacPayloadLimitBps(rate, FfmpegProcessHelper.ClampInternalChannels(channels));
        var payloadBps = targetKbps is { } target ? Math.Min(target * 1000, ceiling) : ceiling;

        // Include encoder priming, frame rounding, the MP4 sample size table, tags and artwork.
        var frames = (long)Math.Ceiling(Math.Max(0, duration.TotalSeconds) * rate / 1024) + 2;
        var payload = (long)Math.Ceiling(frames * 1024d * payloadBps / rate / 8);
        return payload + frames * 4 + 4096 + EstimateCoverBytes(AudioOutputFormat.M4a, cover);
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
