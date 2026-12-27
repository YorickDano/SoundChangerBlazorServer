using NAudio.Wave;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Extracts normalized, quantized waveform peak envelopes from audio files or PCM sample streams.
/// Reads every sample across all channels for full transient fidelity without creating temporary files.
/// </summary>
public static class WaveformPeaksExtractor
{
    public const int DefaultBucketCount = 3200;
    public const int BucketsPerSecond = 200;
    public const int MaxBucketCount = 131_072;
    public const float NormalizationExponent = 0.85f;
    public const float MinGlobalPeak = 0.0001f;
    public const int PeakDecodeSampleRateHz = 8_000;

    /// <summary>Bucket count for a track: ~200 per second, at least 3200, at most 131072.</summary>
    public static int ResolveBucketCount(TimeSpan duration)
    {
        var seconds = duration.TotalSeconds;
        if (!(seconds > 0))
        {
            return DefaultBucketCount;
        }

        return (int)Math.Clamp(Math.Ceiling(seconds * BucketsPerSecond), DefaultBucketCount, MaxBucketCount);
    }

    /// <summary>
    /// Streams <paramref name="source"/> to EOF, tracking per-bucket maximum absolute amplitude
    /// across all channels and normalizing with <see cref="NormalizationExponent"/> into 0..255 bytes.
    /// </summary>
    public static byte[] ComputePeaks(
        ISampleProvider source,
        long expectedTotalFrames,
        int bucketCount = DefaultBucketCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        cancellationToken.ThrowIfCancellationRequested();

        var channels = Math.Max(1, source.WaveFormat.Channels);
        var chunkFrames = 4096;
        var buffer = new float[chunkFrames * channels];
        var rawPeaks = new float[bucketCount];
        var globalMax = MinGlobalPeak;
        long frameIndex = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var read = source.Read(buffer.AsSpan());
            if (read <= 0)
            {
                break;
            }

            var framesRead = read / channels;
            for (var f = 0; f < framesRead; f++, frameIndex++)
            {
                var baseIdx = f * channels;
                var framePeak = 0f;
                for (var c = 0; c < channels; c++)
                {
                    var sample = buffer[baseIdx + c];
                    if (float.IsFinite(sample))
                    {
                        var abs = MathF.Abs(sample);
                        if (abs > framePeak)
                        {
                            framePeak = abs;
                        }
                    }
                }

                if (expectedTotalFrames > 0)
                {
                    var b0 = (int)Math.Clamp((frameIndex * bucketCount) / expectedTotalFrames, 0, bucketCount - 1);
                    var b1 = (int)Math.Clamp(((frameIndex + 1) * bucketCount) / expectedTotalFrames, b0 + 1, bucketCount);
                    for (var b = b0; b < b1; b++)
                    {
                        if (framePeak > rawPeaks[b])
                        {
                            rawPeaks[b] = framePeak;
                        }
                    }
                }

                if (framePeak > globalMax)
                {
                    globalMax = framePeak;
                }
            }
        }

        var result = new byte[bucketCount];
        var invMax = 1f / globalMax;
        for (var i = 0; i < bucketCount; i++)
        {
            var normalized = Math.Clamp(rawPeaks[i] * invMax, 0f, 1f);
            var curved = MathF.Pow(normalized, NormalizationExponent);
            result[i] = (byte)Math.Clamp((int)MathF.Round(curved * 255f), 0, 255);
        }

        return result;
    }

    /// <summary>
    /// Extracts waveform peaks directly in-process for uncompressed WAV/AIFF files, or by streaming
    /// mono 8 kHz float PCM from FFmpeg for compressed and non-standard audio formats.
    /// </summary>
    public static Task<byte[]> ExtractFromFileAsync(
        string path,
        TimeSpan? maxDuration = null,
        CancellationToken cancellationToken = default) =>
        ExtractFromFileCoreAsync(path, ResolveBucketCount, maxDuration, cancellationToken);

    /// <summary>Extracts exactly the requested number of peaks, regardless of track duration.</summary>
    public static Task<byte[]> ExtractFromFileAsync(
        string path,
        int bucketCount,
        TimeSpan? maxDuration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        return ExtractFromFileCoreAsync(path, _ => bucketCount, maxDuration, cancellationToken);
    }

    private static async Task<byte[]> ExtractFromFileCoreAsync(
        string path,
        Func<TimeSpan, int> getBucketCount,
        TimeSpan? maxDuration,
        CancellationToken cancellationToken)
    {
        MediaProbe.ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        var directInput = AudioInput.OpenDirectForPeaksOrNull(path, out var exactFrames, cancellationToken);
        if (directInput is not null)
        {
            using (directInput)
            {
                EnsureWithinDuration(directInput.TotalTime, maxDuration);
                var buckets = getBucketCount(directInput.TotalTime);

                try
                {
                    return await Task.Run(
                        () => ComputePeaks(directInput, exactFrames, buckets, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                    && ex is InvalidDataException or FormatException or InvalidOperationException or EndOfStreamException)
                {
                    CoreDiagnostics.Warn(
                        $"WaveformPeaksExtractor failed to read direct audio ({LogRedaction.Summarize(Path.GetFileName(path))}): {ex.GetType().Name}.");
                    throw UserFacingException.UnreadableAudio();
                }
            }
        }

        var probed = await MediaProbe.ProbeOrThrowAsync(path, cancellationToken).ConfigureAwait(false);
        EnsureWithinDuration(probed.Duration, maxDuration);
        var probedBuckets = getBucketCount(probed.Duration);

        using var reader = FfmpegPcmReader.Start(
            path,
            probedSampleRateHz: PeakDecodeSampleRateHz,
            probedChannels: 1,
            probedDuration: probed.Duration,
            startOffset: null,
            maxDuration: maxDuration,
            cancellationToken: cancellationToken);

        var expectedFrames = Math.Max(1L, (long)Math.Round(probed.Duration.TotalSeconds * reader.WaveFormat.SampleRate));
        try
        {
            return await Task.Run(
                () => ComputePeaks(reader, expectedFrames, probedBuckets, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
        {
            CoreDiagnostics.Warn(
                $"WaveformPeaksExtractor failed to decode compressed audio ({LogRedaction.Summarize(Path.GetFileName(path))}): {ex.GetType().Name}.");
            throw UserFacingException.UnreadableAudio();
        }
    }

    private static void EnsureWithinDuration(TimeSpan duration, TimeSpan? maxDuration)
    {
        if (maxDuration is { } limit && limit > TimeSpan.Zero && duration > limit)
        {
            throw UserFacingException.TrackTooLong(duration, limit);
        }
    }
}
