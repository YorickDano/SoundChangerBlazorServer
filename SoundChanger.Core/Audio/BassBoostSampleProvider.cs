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

        if (_channels == 2)
        {
            var left = _filters[0];
            var right = _filters[1];
            var fullLimit = read & ~1;
            for (var i = 0; i < fullLimit; i += 2)
            {
                buffer[i] = left.Transform(buffer[i]);
                buffer[i + 1] = right.Transform(buffer[i + 1]);
            }

            if (fullLimit < read)
            {
                buffer[fullLimit] = left.Transform(buffer[fullLimit]);
            }

            return read;
        }

        if (_channels == 1)
        {
            var filter = _filters[0];
            for (var i = 0; i < read; i++)
            {
                buffer[i] = filter.Transform(buffer[i]);
            }

            return read;
        }

        var frameLimit = read - (read % _channels);
        for (var offset = 0; offset < frameLimit; offset += _channels)
        {
            for (var ch = 0; ch < _channels; ch++)
            {
                buffer[offset + ch] = _filters[ch].Transform(buffer[offset + ch]);
            }
        }

        for (var i = frameLimit; i < read; i++)
        {
            buffer[i] = _filters[i - frameLimit].Transform(buffer[i]);
        }

        return read;
    }
}
