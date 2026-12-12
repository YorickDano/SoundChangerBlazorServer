using NAudio.Wave;

namespace SoundChanger.Tests.Testing.Audio;

internal sealed class ArraySampleProvider : ISampleProvider
{
    private readonly float[] _samples;
    private int _position;

    public ArraySampleProvider(float[] samples, WaveFormat format)
    {
        _samples = samples;
        WaveFormat = format;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        var available = Math.Min(buffer.Length, _samples.Length - _position);
        _samples.AsSpan(_position, available).CopyTo(buffer);
        _position += available;
        return available;
    }
}
