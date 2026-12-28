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

        if (read % _channels != 0)
        {
            throw new InvalidOperationException(
                $"Upstream sample provider returned {read} samples, which is not aligned to {_channels} channels.");
        }

        for (var i = 0; i < read; i += _channels)
        {
            for (var ch = 0; ch < _channels; ch++)
            {
                buffer[i + ch] = _filters[ch].Transform(buffer[i + ch]);
            }
        }

        return read;
    }
}
