using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class WaveformPeaksExtractorTests
{
    [Theory]
    [InlineData(0, WaveformPeaksExtractor.DefaultBucketCount)]
    [InlineData(-1, WaveformPeaksExtractor.DefaultBucketCount)]
    [InlineData(5, WaveformPeaksExtractor.DefaultBucketCount)]
    [InlineData(60, 12_000)]
    [InlineData(600, 120_000)]
    [InlineData(1800, WaveformPeaksExtractor.MaxBucketCount)]
    [InlineData(3600, WaveformPeaksExtractor.MaxBucketCount)]
    public void ResolveBucketCount_ScalesWithDurationWithinBounds(double seconds, int expectedBuckets)
    {
        var actual = WaveformPeaksExtractor.ResolveBucketCount(TimeSpan.FromSeconds(seconds));
        Assert.Equal(expectedBuckets, actual);
    }

    [Fact]
    public async Task ExtractFromFileAsync_AutoBucketCount_MatchesDuration()
    {
        using var dir = new TestDirectory();
        var wavPath = AudioTestFiles.WriteWave(dir.RootPath, "long.wav", seconds: 30, sampleRate: 8000);
        var ct = TestContext.Current.CancellationToken;

        var autoPeaks = await WaveformPeaksExtractor.ExtractFromFileAsync(wavPath, cancellationToken: ct);
        var explicitPeaks = await WaveformPeaksExtractor.ExtractFromFileAsync(wavPath, bucketCount: 64, cancellationToken: ct);

        Assert.Equal(6000, autoPeaks.Length);
        Assert.Equal(64, explicitPeaks.Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ComputePeaks_MatchesReferenceNormalizationFormulaWithinOneLsb(int channels)
    {
        const int buckets = 32;
        const int frames = 320;
        var samples = new float[frames * channels];

        for (var f = 0; f < frames; f++)
        {
            var t = f / (double)frames;
            var value = (float)(0.25 + 0.7 * Math.Abs(Math.Sin(t * Math.PI * 5)));
            samples[f * channels] = (f % 2 == 0) ? value : -value;
            if (channels == 2)
            {
                samples[f * channels + 1] = value * 0.5f;
            }
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(44_100, channels);
        var actual = WaveformPeaksExtractor.ComputePeaks(
            new ArraySampleProvider(samples, format),
            frames,
            buckets,
            TestContext.Current.CancellationToken);

        // Reference JS formula: Math.pow(peak / globalMax, 0.85) * 255.
        var raw = new double[buckets];
        var globalMax = (double)WaveformPeaksExtractor.MinGlobalPeak;
        for (var f = 0; f < frames; f++)
        {
            var peak = 0.0;
            for (var c = 0; c < channels; c++)
            {
                peak = Math.Max(peak, Math.Abs(samples[f * channels + c]));
            }

            var bucket = (int)((long)f * buckets / frames);
            raw[bucket] = Math.Max(raw[bucket], peak);
            globalMax = Math.Max(globalMax, peak);
        }

        Assert.Equal(buckets, actual.Length);
        for (var i = 0; i < buckets; i++)
        {
            var expected = (int)Math.Round(Math.Pow(raw[i] / globalMax, 0.85) * 255.0);
            Assert.InRange(Math.Abs(actual[i] - expected), 0, 1);
        }
    }

    [Fact]
    public void ComputePeaks_CapturesSingleSampleImpulseInsideLargeBucket()
    {
        const int buckets = 16;
        const int framesPerBucket = 1024;
        const int totalFrames = buckets * framesPerBucket;
        var samples = new float[totalFrames];
        Array.Fill(samples, 0.05f);

        // Place a single full-scale transient at an offset the old JS stride (floor(blockSize / 64)) would skip.
        const int targetBucket = 7;
        var impulseIndex = targetBucket * framesPerBucket + 3;
        samples[impulseIndex] = -1.0f;

        var format = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 1);
        var peaks = WaveformPeaksExtractor.ComputePeaks(
            new ArraySampleProvider(samples, format),
            totalFrames,
            buckets,
            TestContext.Current.CancellationToken);

        Assert.Equal(255, peaks[targetBucket]);
        for (var i = 0; i < buckets; i++)
        {
            if (i != targetBucket)
            {
                Assert.True(peaks[i] < 40, $"Expected quiet bucket {i} to be < 40, got {peaks[i]}.");
            }
        }
    }

    [Fact]
    public void ComputePeaks_HandlesSilenceNonFiniteSamplesShortTracksAndStereoMax()
    {
        var ct = TestContext.Current.CancellationToken;
        var mono = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 1);
        var stereo = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 2);

        // Silence -> all zeros.
        var silence = WaveformPeaksExtractor.ComputePeaks(new ArraySampleProvider(new float[512], mono), 512, 32, ct);
        Assert.Equal(32, silence.Length);
        Assert.All(silence, b => Assert.Equal(0, b));

        // Non-finite samples are ignored safely.
        var badSamples = new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.5f, 0f, 0f, 0f, 0f };
        var sanitized = WaveformPeaksExtractor.ComputePeaks(new ArraySampleProvider(badSamples, mono), badSamples.Length, 4, ct);
        Assert.Equal(255, sanitized[1]);
        Assert.Equal(0, sanitized[0]);
        Assert.Equal(0, sanitized[2]);
        Assert.Equal(0, sanitized[3]);

        // Short track (frames < buckets) fills spanned buckets with no zero gaps.
        var shortSamples = new[] { 1.0f, 1.0f, 1.0f, 1.0f };
        var shortPeaks = WaveformPeaksExtractor.ComputePeaks(new ArraySampleProvider(shortSamples, mono), shortSamples.Length, 16, ct);
        Assert.Equal(16, shortPeaks.Length);
        Assert.All(shortPeaks, b => Assert.Equal(255, b));

        // Stereo takes max abs across both channels.
        var stereoSamples = new[]
        {
            0.0f, -0.8f,
            0.2f, 0.0f
        };
        var stereoPeaks = WaveformPeaksExtractor.ComputePeaks(new ArraySampleProvider(stereoSamples, stereo), 2, 2, ct);
        Assert.Equal(255, stereoPeaks[0]);
        Assert.InRange(stereoPeaks[1], 70, 90);
    }

    [Fact]
    public async Task ExtractFromFileAsync_ReadsWaveDirectlyWithoutExclusiveFileLock()
    {
        using var dir = new TestDirectory();
        var wavPath = AudioTestFiles.WriteWave(dir.RootPath, "sample.wav", seconds: 0.5);
        var ct = TestContext.Current.CancellationToken;

        var peaks = await WaveformPeaksExtractor.ExtractFromFileAsync(wavPath, cancellationToken: ct);

        Assert.Equal(WaveformPeaksExtractor.DefaultBucketCount, peaks.Length);
        Assert.Contains(peaks, b => b > 0);

        // Ensure OpenDirectForPeaksOrNull uses FileShare.Delete so concurrent deletion succeeds on Windows.
        using (var direct = AudioInput.OpenDirectForPeaksOrNull(wavPath, out var exactFrames, ct))
        {
            Assert.NotNull(direct);
            Assert.True(exactFrames > 0);
            File.Delete(wavPath);
        }

        Assert.False(File.Exists(wavPath));
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task ExtractFromFileAsync_DecodesMp3ViaFfmpegWithoutCreatingTempWavs()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;

        // Build a two-segment WAV (quiet first half, loud second half) and encode to MP3
        // so bucket quantization fidelity across quiet vs loud regions is asserted directly.
        const int sampleRate = 44_100;
        const int frames = sampleRate * 2; // 2.0s total (1.0s quiet, 1.0s loud)
        var wavPath = dir.GetFilePath("two-segment.wav");
        using (var writer = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            var chunk = new float[frames];
            for (var i = 0; i < frames; i++)
            {
                var amp = i < frames / 2 ? 0.05f : 0.9f;
                chunk[i] = amp * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
            }

            writer.WriteSamples(chunk, 0, chunk.Length);
        }

        var mp3Path = dir.GetFilePath("two-segment.mp3");
        await AudioProcessor.ConvertToMp3Async(wavPath, mp3Path, bitrateKbps: 128, cancellationToken: ct);
        var tempWavsBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

        var peaks = await WaveformPeaksExtractor.ExtractFromFileAsync(mp3Path, cancellationToken: ct);
        var coarsePeaks = await WaveformPeaksExtractor.ExtractFromFileAsync(mp3Path, bucketCount: 64, cancellationToken: ct);

        Assert.Equal(WaveformPeaksExtractor.DefaultBucketCount, peaks.Length);
        Assert.Contains(peaks, b => b > 0);
        Assert.Equal(64, coarsePeaks.Length);

        // Stay well away from MP3 encoder padding and the midpoint transition.
        var quietInterior = coarsePeaks.AsSpan(8, 16);
        var loudInterior = coarsePeaks.AsSpan(40, 16);
        foreach (var value in quietInterior)
        {
            Assert.True(value < 80, $"Expected quiet MP3 bucket < 80, got {value}.");
        }

        foreach (var value in loudInterior)
        {
            Assert.True(value >= 200, $"Expected loud MP3 bucket >= 200, got {value}.");
        }

        FfmpegTestHelpers.AssertNoNewTempWavs(tempWavsBefore);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task ExtractFromFileAsync_Mp3WithCoverArt_ReturnsPeaks()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            "cover.mp3",
            audioCodec: "libmp3lame",
            imageCodec: "png",
            forceFormat: null,
            ct);

        var peaks = await WaveformPeaksExtractor.ExtractFromFileAsync(mp3Path, cancellationToken: ct);

        Assert.Equal(WaveformPeaksExtractor.DefaultBucketCount, peaks.Length);
        Assert.Contains(peaks, b => b > 0);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task ExtractFromFileAsync_SixChannelWav_UsesFfmpegPath()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var wavPath = AudioTestFiles.WritePcmWave(
            dir.RootPath,
            "surround51.wav",
            seconds: 0.5,
            sampleRate: 48_000,
            channels: 6);

        Assert.Null(AudioInput.OpenDirectForPeaksOrNull(wavPath, out _, ct));

        var peaks = await WaveformPeaksExtractor.ExtractFromFileAsync(wavPath, cancellationToken: ct);

        Assert.Equal(WaveformPeaksExtractor.DefaultBucketCount, peaks.Length);
        Assert.Contains(peaks, b => b > 0);
    }
}
