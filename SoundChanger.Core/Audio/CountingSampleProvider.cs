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
    private readonly Action<TimeSpan>? _onProgress;
    private readonly long _progressStepFrames;
    private long _totalSamples;
    private long _nextProgressFrame;

    public CountingSampleProvider(ISampleProvider source, Action<TimeSpan>? onProgress = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _onProgress = onProgress;
        _progressStepFrames = Math.Max(1, source.WaveFormat.SampleRate / 4);
        _nextProgressFrame = _progressStepFrames;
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
            if (_onProgress is not null)
            {
                var frames = TotalFrames;
                if (frames >= _nextProgressFrame)
                {
                    _nextProgressFrame = frames + _progressStepFrames;
                    _onProgress(Duration);
                }
            }
        }

        return read;
    }
}
