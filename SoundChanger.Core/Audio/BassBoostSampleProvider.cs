using NAudio.Dsp;
using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Applies a 100 Hz low-shelf filter independently to each channel so exported
/// tracks match the browser's real-time Web Audio BiquadFilterNode bass boost.
/// </summary>
public sealed class BassBoostSampleProvider : ISampleProvider
{
    public const float ShelfFrequencyHz = 100f;
    private const float Slope = 0.707f;

    private readonly ISampleProvider _source;
    private readonly BiQuadFilter[] _filters;
    private readonly int _channels;

    public BassBoostSampleProvider(ISampleProvider source, float gainDb)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));

        _channels = source.WaveFormat.Channels;
        if (_channels <= 0)
        {
            throw new ArgumentException("Source audio must have at least one channel.", nameof(source));
        }

        _filters = new BiQuadFilter[_channels];
        for (var ch = 0; ch < _channels; ch++)
        {
            _filters[ch] = BiQuadFilter.LowShelf(source.WaveFormat.SampleRate, ShelfFrequencyHz, Slope, gainDb);
        }
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(Span<float> buffer)
    {
        var read = _source.Read(buffer);
        if (read <= 0)
        {
            return read;
        }

        for (var i = 0; i < read; i++)
        {
            var channel = i % _channels;
            buffer[i] = _filters[channel].Transform(buffer[i]);
        }

        return read;
    }
}
