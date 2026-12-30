using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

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
        var input = Signals.Sine(SampleRate, channels: 1, seconds: 1.0);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)));

        var outputCount = provider.ReadAll().Length;

        Assert.InRange(outputCount, input.Length * 0.90, input.Length * 1.10);
    }

    [Fact]
    public void Read_DoubleTempo_HalvesOutputSampleCount()
    {
        var input = Signals.Sine(SampleRate, channels: 1, seconds: 2.0);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)))
        {
            Tempo = 2.0
        };

        var outputCount = provider.ReadAll().Length;

        Assert.InRange(outputCount, input.Length * 0.40, input.Length * 0.60);
    }

    [Fact]
    public void Read_HalfTempo_DoublesOutputSampleCount()
    {
        var input = Signals.Sine(SampleRate, channels: 1, seconds: 1.0);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)))
        {
            Tempo = 0.5
        };

        var outputCount = provider.ReadAll().Length;

        Assert.InRange(outputCount, input.Length * 1.80, input.Length * 2.20);
    }

    [Fact]
    public void Read_PitchShiftOnStereo_PreservesDurationAndFrameAlignment()
    {
        var input = Signals.Sine(SampleRate, channels: 2, seconds: 1.5);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)))
        {
            Pitch = 1.25
        };

        // Use an odd-sized read buffer to exercise stereo frame alignment & carryover handling.
        var outputCount = provider.ReadAll(bufferLength: 511).Length;

        Assert.Equal(0, outputCount % 2);
        Assert.InRange(outputCount, input.Length * 0.90, input.Length * 1.10);
    }

    [Fact]
    public void Read_BufferSmallerThanSingleFrame_ReturnsZero()
    {
        var input = Signals.Sine(SampleRate, channels: 2, seconds: 0.2);
        var provider = new SoundTouchSampleProvider(
            new ArraySampleProvider(input, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)));

        Span<float> tiny = stackalloc float[1];
        Assert.Equal(0, provider.Read(tiny));
    }
}
