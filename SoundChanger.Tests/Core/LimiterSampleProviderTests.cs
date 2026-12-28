using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class LimiterSampleProviderTests
{
    [Fact]
    public void Read_LoudSineWave_StaysWithinUnityAndHasFarLowerThdThanHardClipping()
    {
        const int sampleRate = 44100;
        const double frequency = 440.0;
        const int totalFrames = sampleRate / 2; // 0.5 s
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
        {
            input[i] = 3.0f * MathF.Sin((float)(2.0 * Math.PI * frequency * i / sampleRate));
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 1);
        var limited = ReadAll(new LimiterSampleProvider(new ArraySampleProvider(input, format)));
        var hardClipped = HardClip(input);

        Assert.Equal(input.Length, limited.Length);
        Assert.All(limited, sample => Assert.InRange(sample, -1.0001f, 1.0001f));

        // Analyze 4410 steady-state samples (= exact 44 cycles of 440 Hz at 44100 Hz, zero spectral leakage).
        const int analysisOffset = 4410;
        const int analysisLength = 4410;
        var limitedThd = ComputeSineThd(limited.AsSpan(analysisOffset, analysisLength), sampleRate, frequency);
        var clippedThd = ComputeSineThd(hardClipped.AsSpan(analysisOffset, analysisLength), sampleRate, frequency);

        Assert.True(clippedThd > 0.30, $"Expected severe harmonic distortion from hard clipping, got THD={clippedThd:F4}.");
        Assert.True(limitedThd < clippedThd * 0.15, $"Expected soft-knee limiter THD ({limitedThd:F4}) to be far below hard-clipped THD ({clippedThd:F4}).");
    }

    [Fact]
    public void Read_QuietSignalBelowKnee_PassesThroughUnattenuated()
    {
        const int sampleRate = 44100;
        const int totalFrames = 4096;
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
        {
            input[i] = 0.85f * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 1);
        var output = ReadAll(new LimiterSampleProvider(new ArraySampleProvider(input, format)));

        Assert.Equal(input.Length, output.Length);
        Assert.Equal(input, output);
    }

    [Fact]
    public void Read_BelowThreshold_IsBitExact()
    {
        const int sampleRate = 48_000;
        const int totalFrames = 8192;
        var peakScale = MathF.Pow(10f, -1.1f / 20f);
        var rng = new Random(42);
        var input = new float[totalFrames * 2];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * peakScale);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 2);
        var limiter = new LimiterSampleProvider(new ArraySampleProvider(input, format));
        var output = ReadAll(limiter);

        Assert.Equal(input.Length, output.Length);
        Assert.Equal(0, limiter.SafetyClampCount);
        for (var i = 0; i < input.Length; i++)
        {
            Assert.Equal(input[i], output[i]);
        }
    }

    [Theory]
    [InlineData(-0.5)]
    [InlineData(0.0)]
    public void StaticCurve_MatchesSpecWithin0_1Db(double inputDbfs)
    {
        const int sampleRate = 48_000;
        const double freqHz = 1000.0;
        const int totalFrames = sampleRate / 2; // 0.5 s
        var amplitude = (float)Math.Pow(10.0, inputDbfs / 20.0);
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
        {
            input[i] = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / sampleRate));
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 1);
        var output = ReadAll(new LimiterSampleProvider(new ArraySampleProvider(input, format)));

        // Inspect steady-state region (skip first/last 50 ms).
        var steadyStart = sampleRate / 20;
        var steadyEnd = totalFrames - steadyStart;
        var outputPeak = 0f;
        for (var i = steadyStart; i < steadyEnd; i++)
        {
            outputPeak = MathF.Max(outputPeak, MathF.Abs(output[i]));
        }

        var outputDbfs = 20.0 * Math.Log10(outputPeak);
        const double threshold = -1.0;
        const double knee = 6.0;
        const double slope = 1.0 - (1.0 / 12.0);
        var expectedGr = slope * Math.Pow(inputDbfs - threshold, 2.0) / (2.0 * knee);
        var expectedOutputDbfs = inputDbfs - expectedGr;

        Assert.InRange(outputDbfs, expectedOutputDbfs - 0.1, expectedOutputDbfs + 0.1);
    }

    [Theory]
    [InlineData(44_100, 1, false)]
    [InlineData(44_100, 2, false)]
    [InlineData(48_000, 1, false)]
    [InlineData(48_000, 2, false)]
    [InlineData(44_100, 1, true)]
    [InlineData(44_100, 2, true)]
    [InlineData(48_000, 1, true)]
    [InlineData(48_000, 2, true)]
    public void Step_Minus40To20Dbfs_NeverExceedsCeiling_NoSafetyClamp(int sampleRate, int channels, bool whiteNoise)
    {
        var stepFrame = sampleRate / 10; // 100 ms quiet -> 200 ms hot
        var totalFrames = sampleRate * 3 / 10;
        var quietAmp = MathF.Pow(10f, -40f / 20f);
        var hotAmp = MathF.Pow(10f, 20f / 20f); // 10.0x (+20 dBFS)
        var input = new float[totalFrames * channels];
        var rng = new Random(999);

        for (var f = 0; f < totalFrames; f++)
        {
            var amp = f < stepFrame ? quietAmp : hotAmp;
            var sine = MathF.Sin(2f * MathF.PI * 1000f * f / sampleRate);
            for (var ch = 0; ch < channels; ch++)
            {
                var sample = whiteNoise ? (float)(rng.NextDouble() * 2.0 - 1.0) : sine;
                input[f * channels + ch] = amp * sample;
            }
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        var limiter = new LimiterSampleProvider(new ArraySampleProvider(input, format));
        var output = ReadAll(limiter);

        Assert.Equal(input.Length, output.Length);
        Assert.Equal(0, limiter.SafetyClampCount);
        Assert.All(output, sample => Assert.InRange(sample, -1.0f, 1.0f));
    }

    [Fact]
    public void Volume4_NoFlatTops()
    {
        const int sampleRate = 48_000;
        const int totalFrames = sampleRate / 2;
        var amp = MathF.Pow(10f, 12f / 20f); // +12 dBFS (~Volume 4)
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
        {
            input[i] = amp * MathF.Sin(2f * MathF.PI * 1000f * i / sampleRate);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 1);
        var limiter = new LimiterSampleProvider(new ArraySampleProvider(input, format));
        var output = ReadAll(limiter);

        Assert.Equal(0, limiter.SafetyClampCount);
        AudioAssertions.AssertNoFlatTopRuns(output);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(100)]
    public void Read_TrackShorterThanLookahead_FlushesExactLengthWithoutClipping(int frameCount)
    {
        const int sampleRate = 48_000; // lookahead = 240 frames
        var input = new float[frameCount * 2];
        for (var i = 0; i < frameCount; i++)
        {
            input[i * 2] = 4.0f * MathF.Sin(2f * MathF.PI * 1000f * i / sampleRate);
            input[i * 2 + 1] = -3.0f * MathF.Cos(2f * MathF.PI * 1000f * i / sampleRate);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 2);
        var limiter = new LimiterSampleProvider(new ArraySampleProvider(input, format));
        var output = ReadAll(limiter);

        Assert.Equal(input.Length, output.Length);
        Assert.Equal(0, limiter.SafetyClampCount);
        Assert.All(output, sample => Assert.InRange(sample, -1.0f, 1.0f));

        // Verify identical flush under odd 3-sample source chunks and small 6-sample (3-frame) reads.
        var chunkedLimiter = new LimiterSampleProvider(new ChunkedSampleProvider(input, format, maxSamplesPerRead: 3));
        var chunkedOutput = new List<float>();
        var smallBuf = new float[6];
        int read;
        while ((read = chunkedLimiter.Read(smallBuf.AsSpan())) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                chunkedOutput.Add(smallBuf[i]);
            }
        }

        Assert.Equal(0, chunkedLimiter.SafetyClampCount);
        Assert.Equal(output, chunkedOutput);
    }

    [Fact]
    public void Read_StereoSignal_PreservesLeftRightBalanceUnderLimiting()
    {
        const int sampleRate = 44100;
        const int totalFrames = 4096;
        var input = new float[totalFrames * 2];
        for (var i = 0; i < totalFrames; i++)
        {
            var wave = MathF.Sin(2f * MathF.PI * 300f * i / sampleRate);
            input[i * 2] = 3.0f * wave;     // Left: 3.0
            input[i * 2 + 1] = 1.5f * wave; // Right: 1.5 (exact 2:1 ratio)
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 2);
        var output = ReadAll(new LimiterSampleProvider(new ArraySampleProvider(input, format)));

        Assert.Equal(input.Length, output.Length);

        for (var frame = 1000; frame < totalFrames - 200; frame++)
        {
            var left = output[frame * 2];
            var right = output[frame * 2 + 1];
            if (MathF.Abs(right) > 0.1f)
            {
                Assert.InRange(left / right, 1.99f, 2.01f);
            }
        }
    }

    [Fact]
    public void Read_MisalignedBufferForStereo_ThrowsArgumentException()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44100, channels: 2);
        var limiter = new LimiterSampleProvider(new ArraySampleProvider(new float[128], format));

        Assert.Throws<ArgumentException>(() => limiter.Read(new float[15].AsSpan()));
    }

    [Fact]
    public void Read_PartialAndUnalignedSourceChunks_ProducesBitExactSameOutputAsFullReads()
    {
        const int sampleRate = 44100;
        const int totalFrames = 2048;
        var input = new float[totalFrames * 2];
        for (var i = 0; i < totalFrames; i++)
        {
            var wave = MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
            input[i * 2] = 2.5f * wave;
            input[i * 2 + 1] = 1.8f * wave;
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 2);
        var baseline = ReadAll(new LimiterSampleProvider(new ArraySampleProvider(input, format)));

        // Feed odd 3-sample chunks (1.5 stereo frames at a time) and pull small 14-sample (7-frame) reads.
        var chunkedLimiter = new LimiterSampleProvider(new ChunkedSampleProvider(input, format, maxSamplesPerRead: 3));
        var chunkedOutput = new List<float>();
        var smallBuf = new float[14];
        int read;
        while ((read = chunkedLimiter.Read(smallBuf.AsSpan())) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                chunkedOutput.Add(smallBuf[i]);
            }
        }

        Assert.Equal(baseline.Length, chunkedOutput.Count);
        for (var i = 0; i < baseline.Length; i++)
        {
            Assert.Equal(baseline[i], chunkedOutput[i]);
        }
    }

    private sealed class ChunkedSampleProvider(float[] samples, WaveFormat format, int maxSamplesPerRead) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat => format;

        public int Read(Span<float> buffer)
        {
            var available = Math.Min(Math.Min(buffer.Length, maxSamplesPerRead), samples.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            samples.AsSpan(_position, available).CopyTo(buffer);
            _position += available;
            return available;
        }
    }

    private static double ComputeSineThd(ReadOnlySpan<float> samples, int sampleRate, double fundamentalHz)
    {
        var n = samples.Length;
        double mean = 0;
        for (var i = 0; i < n; i++)
        {
            mean += samples[i];
        }
        mean /= n;

        double totalAcPower = 0;
        double cosSum = 0;
        double sinSum = 0;
        var omega = 2.0 * Math.PI * fundamentalHz / sampleRate;

        for (var i = 0; i < n; i++)
        {
            var x = samples[i] - mean;
            totalAcPower += x * x;
            cosSum += x * Math.Cos(omega * i);
            sinSum += x * Math.Sin(omega * i);
        }

        totalAcPower /= n;
        var fundamentalPower = 2.0 * (cosSum * cosSum + sinSum * sinSum) / ((double)n * n);
        var harmonicPower = Math.Max(0.0, totalAcPower - fundamentalPower);
        return fundamentalPower > 0 ? Math.Sqrt(harmonicPower / fundamentalPower) : double.PositiveInfinity;
    }

    private static float[] ReadAll(ISampleProvider provider)
    {
        var result = new List<float>();
        var chunk = new float[1024];
        int read;
        while ((read = provider.Read(chunk.AsSpan())) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                result.Add(chunk[i]);
            }
        }

        return [.. result];
    }

    private static float[] HardClip(float[] input)
    {
        var output = new float[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            output[i] = Math.Clamp(input[i], -1f, 1f);
        }

        return output;
    }
}
