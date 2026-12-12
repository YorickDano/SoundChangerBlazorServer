using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class SoundTouchSampleProviderTests
{
    private const int SampleRate = 44100;

    [Fact]
    public void Constructor_RejectsNullOrNonFloatSource()
    {
        Assert.Throws<ArgumentNullException>(() => new SoundTouchSampleProvider(null!));

        var pcm16 = new ArraySampleProvider(new float[100], new WaveFormat(SampleRate, 16, 1));
        Assert.Throws<ArgumentException>(() => new SoundTouchSampleProvider(pcm16));
    }

    [Fact]
    public void Read_DefaultSettings_PreservesApproximateDuration()
    {
        var input = CreateSineSamples(seconds: 1.0, channels: 1);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)));

        var outputCount = DrainAllSamples(provider);

        Assert.InRange(outputCount, input.Length * 0.90, input.Length * 1.10);
    }

    [Fact]
    public void Read_DoubleTempo_HalvesOutputSampleCount()
    {
        var input = CreateSineSamples(seconds: 2.0, channels: 1);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)))
        {
            Tempo = 2.0
        };

        var outputCount = DrainAllSamples(provider);

        Assert.InRange(outputCount, input.Length * 0.40, input.Length * 0.60);
    }

    [Fact]
    public void Read_HalfTempo_DoublesOutputSampleCount()
    {
        var input = CreateSineSamples(seconds: 1.0, channels: 1);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)))
        {
            Tempo = 0.5
        };

        var outputCount = DrainAllSamples(provider);

        Assert.InRange(outputCount, input.Length * 1.80, input.Length * 2.20);
    }

    [Fact]
    public void Read_PitchShiftOnStereo_PreservesDurationAndFrameAlignment()
    {
        var input = CreateSineSamples(seconds: 1.5, channels: 2);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)))
        {
            Pitch = 1.25
        };

        // Use an odd-sized read buffer to exercise stereo frame alignment & carryover handling.
        var outputCount = DrainAllSamples(provider, bufferLength: 511);

        Assert.Equal(0, outputCount % 2);
        Assert.InRange(outputCount, input.Length * 0.90, input.Length * 1.10);
    }

    [Fact]
    public void Read_BufferSmallerThanSingleFrame_ReturnsZero()
    {
        var input = CreateSineSamples(seconds: 0.2, channels: 2);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)));

        Span<float> tiny = stackalloc float[1];
        Assert.Equal(0, provider.Read(tiny));
    }

    private static float[] CreateSineSamples(double seconds, int channels)
    {
        var frames = (int)(SampleRate * seconds);
        var samples = new float[frames * channels];
        for (var frame = 0; frame < frames; frame++)
        {
            var value = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * frame / SampleRate));
            for (var ch = 0; ch < channels; ch++)
            {
                samples[frame * channels + ch] = value;
            }
        }

        return samples;
    }

    private static int DrainAllSamples(ISampleProvider provider, int bufferLength = 2048)
    {
        var buffer = new float[bufferLength];
        var total = 0;

        while (true)
        {
            var read = provider.Read(buffer);
            if (read == 0)
            {
                return total;
            }

            total += read;
        }
    }
}
