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
}
