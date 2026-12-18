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
}
