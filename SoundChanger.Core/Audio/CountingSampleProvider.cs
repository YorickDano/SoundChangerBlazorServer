using NAudio.Wave;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Passthrough <see cref="ISampleProvider"/> that counts emitted samples and computes
/// exact output <see cref="AudioMediaInfo"/> without re-probing the encoded output file.
/// </summary>
public sealed class CountingSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private long _totalSamples;

    public CountingSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public long TotalSamples => _totalSamples;

    public long TotalFrames => WaveFormat.Channels > 0 ? _totalSamples / WaveFormat.Channels : 0;

    public TimeSpan Duration =>
        WaveFormat.SampleRate > 0 && WaveFormat.Channels > 0
            ? TimeSpan.FromSeconds((double)TotalFrames / WaveFormat.SampleRate)
            : TimeSpan.Zero;

    public AudioMediaInfo MediaInfo => new(Duration, WaveFormat.SampleRate, WaveFormat.Channels);

    public int Read(Span<float> buffer)
    {
        var read = _source.Read(buffer);
        if (read > 0)
        {
            _totalSamples += read;
        }

        return read;
    }
}
