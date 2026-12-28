using NAudio.Wave;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Single-pass output guard wrapping an <see cref="ISampleProvider"/>: checks cancellation,
/// counts emitted frames for exact <see cref="AudioMediaInfo"/> and progress callbacks,
/// and enforces output duration and WAV byte ceilings.
/// </summary>
internal sealed class OutputGuardSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly TimeSpan _maxDuration;
    private readonly long _maxFramesByDuration;
    private readonly long? _maxFramesByWavSize;
    private readonly Action<TimeSpan>? _onProgress;
    private readonly long _progressStepFrames;
    private readonly CancellationToken _cancellationToken;
    private readonly int _channels;
    private long _totalSamples;
    private long _nextProgressFrame;

    public OutputGuardSampleProvider(
        ISampleProvider source,
        TimeSpan maxDuration,
        long? maxWavBytes = null,
        Action<TimeSpan>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _maxDuration = maxDuration;
        _onProgress = onProgress;
        _cancellationToken = cancellationToken;
        _channels = Math.Max(1, source.WaveFormat.Channels);

        var sampleRate = Math.Max(1, source.WaveFormat.SampleRate);
        _maxFramesByDuration = (long)Math.Ceiling((maxDuration.TotalSeconds + MediaProbe.FfmpegCapMarginSeconds) * sampleRate);

        if (maxWavBytes is > 44)
        {
            _maxFramesByWavSize = (maxWavBytes.Value - 44) / (_channels * sizeof(short));
        }

        _progressStepFrames = Math.Max(1, sampleRate / 4);
        _nextProgressFrame = _progressStepFrames;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public long TotalFrames => _totalSamples / _channels;

    public TimeSpan Duration =>
        WaveFormat.SampleRate > 0
            ? TimeSpan.FromSeconds((double)TotalFrames / WaveFormat.SampleRate)
            : TimeSpan.Zero;

    public AudioMediaInfo MediaInfo => new(Duration, WaveFormat.SampleRate, WaveFormat.Channels);

    public int Read(Span<float> buffer)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        var read = _source.Read(buffer);
        if (read <= 0)
        {
            return read;
        }

        _totalSamples += read;
        var frames = TotalFrames;

        if (_maxFramesByWavSize is { } wavFrameCap && frames > wavFrameCap)
        {
            throw UserFacingException.WavTooLarge(AudioSizeEstimator.MaxSafeWavBytes);
        }

        if (frames > _maxFramesByDuration)
        {
            throw UserFacingException.OutputTooLong(Duration, _maxDuration);
        }

        if (_onProgress is not null && frames >= _nextProgressFrame)
        {
            _nextProgressFrame = frames + _progressStepFrames;
            _onProgress(Duration);
        }

        return read;
    }
}
