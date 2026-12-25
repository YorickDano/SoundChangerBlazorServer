using NAudio.Dsp;
using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Applies a 100 Hz RBJ low-shelf filter (slope S = 1.0) independently to each channel,
/// matching the Web Audio <c>BiquadFilterNode</c> lowshelf used in Studio live preview.
/// </summary>
public sealed class BassBoostSampleProvider : ISampleProvider
{
    public const float ShelfFrequencyHz = 100f;
    private const float Slope = 1.0f;

    private readonly ISampleProvider _source;
    private readonly BiQuadFilter[] _filters;
    private readonly int _channels;
    private int _channelOffset;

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

        if (_channels == 1)
        {
            var filter = _filters[0];
            for (var i = 0; i < read; i++)
            {
                buffer[i] = filter.Transform(buffer[i]);
            }

            return read;
        }

        if (_channels == 2)
        {
            var left = _filters[0];
            var right = _filters[1];
            var i = 0;

            if (_channelOffset == 1)
            {
                buffer[0] = right.Transform(buffer[0]);
                _channelOffset = 0;
                i = 1;
            }

            var pairEnd = i + ((read - i) & ~1);
            for (; i < pairEnd; i += 2)
            {
                buffer[i] = left.Transform(buffer[i]);
                buffer[i + 1] = right.Transform(buffer[i + 1]);
            }

            if (i < read)
            {
                buffer[i] = left.Transform(buffer[i]);
                _channelOffset = 1;
            }

            return read;
        }

        var index = 0;
        if (_channelOffset != 0)
        {
            var alignCount = Math.Min(read, _channels - _channelOffset);
            for (var k = 0; k < alignCount; k++)
            {
                buffer[index] = _filters[_channelOffset].Transform(buffer[index]);
                index++;
                _channelOffset++;
            }

            if (_channelOffset == _channels)
            {
                _channelOffset = 0;
            }
        }

        var remaining = read - index;
        var frameLimit = index + remaining - (remaining % _channels);
        for (; index < frameLimit; index += _channels)
        {
            for (var ch = 0; ch < _channels; ch++)
            {
                buffer[index + ch] = _filters[ch].Transform(buffer[index + ch]);
            }
        }

        while (index < read)
        {
            buffer[index] = _filters[_channelOffset].Transform(buffer[index]);
            index++;
            _channelOffset++;
        }

        return read;
    }
}
