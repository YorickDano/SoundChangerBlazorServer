using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class BassBoostSampleProviderTests
{
    [Fact]
    public void Read_BoostsLowFrequencySignal()
    {
        const int sampleRate = 44100;
        const int length = 4096;
        var lowSine = new float[length];
        for (var i = 0; i < length; i++)
        {
            lowSine[i] = 0.25f * MathF.Sin(2f * MathF.PI * 60f * i / sampleRate);
        }

        var source = new ArraySampleProvider(lowSine, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
        var provider = new BassBoostSampleProvider(source, gainDb: 6f);
        var output = new float[length];

        var read = provider.Read(output);

        Assert.Equal(length, read);
        var inputRms = MathF.Sqrt(lowSine.Skip(1024).Average(s => s * s));
        var outputRms = MathF.Sqrt(output.Skip(1024).Average(s => s * s));
        Assert.True(outputRms > inputRms * 1.4f, $"Expected low-frequency boost, got {outputRms} vs {inputRms}.");
    }

    [Fact]
    public void Read_CutsLowFrequencySignalWhenGainIsNegative()
    {
        const int sampleRate = 44100;
        const int length = 4096;
        var lowSine = new float[length];
        for (var i = 0; i < length; i++)
        {
            lowSine[i] = 0.5f * MathF.Sin(2f * MathF.PI * 60f * i / sampleRate);
        }

        var source = new ArraySampleProvider(lowSine, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
        var provider = new BassBoostSampleProvider(source, gainDb: -6f);
        var output = new float[length];

        var read = provider.Read(output);

        Assert.Equal(length, read);
        var inputRms = MathF.Sqrt(lowSine.Skip(1024).Average(s => s * s));
        var outputRms = MathF.Sqrt(output.Skip(1024).Average(s => s * s));
        Assert.True(outputRms < inputRms * 0.75f, $"Expected low-frequency cut, got {outputRms} vs {inputRms}.");
    }

    [Fact]
    public void Read_StereoSignal_FiltersEachChannelIndependentlyWithoutCrossTalk()
    {
        const int sampleRate = 44100;
        const int frames = 4096;
        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            stereo[i * 2] = 0.25f * MathF.Sin(2f * MathF.PI * 60f * i / sampleRate);
            stereo[i * 2 + 1] = 0f; // Silent right channel
        }

        var source = new ArraySampleProvider(stereo, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2));
        var provider = new BassBoostSampleProvider(source, gainDb: 6f);
        var output = new float[stereo.Length];

        var read = provider.Read(output);

        Assert.Equal(stereo.Length, read);
        double leftEnergy = 0;
        double rightEnergy = 0;
        for (var i = 1024; i < frames; i++)
        {
            leftEnergy += output[i * 2] * output[i * 2];
            rightEnergy += output[i * 2 + 1] * output[i * 2 + 1];
        }

        Assert.True(leftEnergy > 0.1);
        Assert.Equal(0.0, rightEnergy, precision: 6);
    }

    [Fact]
    public void Read_UnalignedStereoChunks_PreservesChannelPhaseIdenticalToFullReads()
    {
        const int sampleRate = 44100;
        const int frames = 1024;
        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            stereo[i * 2] = 0.25f * MathF.Sin(2f * MathF.PI * 60f * i / sampleRate);
            stereo[i * 2 + 1] = -0.15f * MathF.Cos(2f * MathF.PI * 90f * i / sampleRate);
        }

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        var baseline = new float[stereo.Length];
        var baselineProvider = new BassBoostSampleProvider(new ArraySampleProvider(stereo, format), gainDb: 6f);
        Assert.Equal(stereo.Length, baselineProvider.Read(baseline));

        // Read in odd 3-sample chunks (1.5 stereo frames) to exercise cross-call channel offset tracking.
        var chunkedProvider = new BassBoostSampleProvider(new ArraySampleProvider(stereo, format), gainDb: 6f);
        var chunked = new float[stereo.Length];
        var offset = 0;
        while (offset < chunked.Length)
        {
            var count = Math.Min(3, chunked.Length - offset);
            var read = chunkedProvider.Read(chunked.AsSpan(offset, count));
            Assert.True(read > 0);
            offset += read;
        }

        for (var i = 0; i < baseline.Length; i++)
        {
            Assert.Equal(baseline[i], chunked[i]);
        }
    }

    [Theory]
    [InlineData(10f, 50.0)]
    [InlineData(10f, 100.0)]
    [InlineData(10f, 200.0)]
    [InlineData(10f, 400.0)]
    [InlineData(-10f, 50.0)]
    [InlineData(-10f, 100.0)]
    [InlineData(-10f, 200.0)]
    [InlineData(-10f, 400.0)]
    [InlineData(5f, 50.0)]
    [InlineData(5f, 100.0)]
    [InlineData(5f, 200.0)]
    [InlineData(5f, 400.0)]
    [InlineData(-5f, 50.0)]
    [InlineData(-5f, 100.0)]
    [InlineData(-5f, 200.0)]
    [InlineData(-5f, 400.0)]
    public void LowShelf_MatchesRbjSlope1_Within0_1Db(float gainDb, double testFreqHz)
    {
        const int sampleRate = 48_000;
        const int totalFrames = sampleRate; // 1 s (48000 samples = integer cycles for 50, 100, 200, 400 Hz)
        const int settleFrames = sampleRate / 2;
        var input = new float[totalFrames];
        for (var i = 0; i < totalFrames; i++)
        {
            input[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * testFreqHz * i / sampleRate));
        }

        var source = new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
        var provider = new BassBoostSampleProvider(source, gainDb);
        var output = new float[totalFrames];
        Assert.Equal(totalFrames, provider.Read(output));

        double inSumSq = 0;
        double outSumSq = 0;
        for (var i = settleFrames; i < totalFrames; i++)
        {
            inSumSq += (double)input[i] * input[i];
            outSumSq += (double)output[i] * output[i];
        }

        var measuredDb = 10.0 * Math.Log10(outSumSq / inSumSq);
        var expectedDb = ComputeRbjLowShelfMagnitudeDb(sampleRate, BassBoostSampleProvider.ShelfFrequencyHz, slope: 1.0, gainDb, testFreqHz);

        Assert.InRange(measuredDb, expectedDb - 0.1, expectedDb + 0.1);
    }

    private static double ComputeRbjLowShelfMagnitudeDb(
        double sampleRate,
        double shelfFreqHz,
        double slope,
        double gainDb,
        double evalFreqHz)
    {
        var a = Math.Pow(10.0, gainDb / 40.0);
        var w0 = 2.0 * Math.PI * shelfFreqHz / sampleRate;
        var cosW0 = Math.Cos(w0);
        var sinW0 = Math.Sin(w0);
        var alpha = (sinW0 / 2.0) * Math.Sqrt((a + 1.0 / a) * (1.0 / slope - 1.0) + 2.0);
        var twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

        var b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
        var b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
        var b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
        var a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
        var a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
        var a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;

        var w = 2.0 * Math.PI * evalFreqHz / sampleRate;
        var cosW = Math.Cos(w);
        var sinW = Math.Sin(w);
        var cos2W = Math.Cos(2.0 * w);
        var sin2W = Math.Sin(2.0 * w);

        var numRe = b0 + b1 * cosW + b2 * cos2W;
        var numIm = -b1 * sinW - b2 * sin2W;
        var denRe = a0 + a1 * cosW + a2 * cos2W;
        var denIm = -a1 * sinW - a2 * sin2W;

        var magSq = (numRe * numRe + numIm * numIm) / (denRe * denRe + denIm * denIm);
        return 10.0 * Math.Log10(magSq);
    }
}
