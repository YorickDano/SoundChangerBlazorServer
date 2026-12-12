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
        var hardClipped = ReadAll(new ClampingSampleProvider(new ArraySampleProvider(input, format)));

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
            input[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels: 1);
        var output = ReadAll(new LimiterSampleProvider(new ArraySampleProvider(input, format)));

        Assert.Equal(input.Length, output.Length);

        var peakIn = input.Max(MathF.Abs);
        var peakOut = output.Max(MathF.Abs);
        Assert.InRange(peakOut, peakIn - 0.001f, peakIn + 0.001f);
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
}
