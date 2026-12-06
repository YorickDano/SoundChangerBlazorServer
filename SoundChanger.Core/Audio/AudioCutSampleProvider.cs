using NAudio.Wave;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Sample-accurate streaming audio cutter that supports both keeping a selected
/// segment (trim) and removing a selected segment (cut-out + stitch), with smooth
/// raised-cosine fade-in/fade-out and equal-power splice crossfading.
/// </summary>
public sealed class AudioCutSampleProvider : ISampleProvider
{
    public const double MaxFadeSeconds = 10.0;
    public const double MaxCrossfadeSeconds = 5.0;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly AudioCutMode _mode;
    private readonly long _startFrame;
    private readonly long _endFrame;
    private readonly long _partBFrames;
    private readonly long _totalOutputFrames;
    private readonly long _fadeInFrames;
    private readonly long _fadeOutFrames;
    private readonly int _crossfadeFrames;

    private long _sourceFramesConsumed;
    private long _outputFramesEmitted;
    private bool _skippedPrefix;
    private bool _skippedRemovedSegment;
    private float[]? _crossfadeTailA;
    private int _crossfadeTailLengthFrames;
    private int _crossfadePositionFrames;
    private readonly float[] _scratchBuffer;

    public AudioCutSampleProvider(
        ISampleProvider source,
        TimeSpan sourceDuration,
        AudioCutSettings settings)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        _source = source;
        _channels = source.WaveFormat.Channels;
        var sampleRate = source.WaveFormat.SampleRate;
        var totalSourceFrames = (long)Math.Round(sourceDuration.TotalSeconds * sampleRate);

        if (totalSourceFrames <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceDuration), "Audio duration must be positive.");
        }

        if (!double.IsFinite(settings.StartSeconds)
            || !double.IsFinite(settings.EndSeconds)
            || settings.StartSeconds < 0
            || settings.EndSeconds <= settings.StartSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "The cut range is invalid.");
        }

        var startFrame = (long)Math.Round(settings.StartSeconds * sampleRate);
        var rawEndFrame = (long)Math.Round(settings.EndSeconds * sampleRate);

        if (startFrame >= totalSourceFrames)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Cut start time is beyond the audio duration.");
        }

        var endFrame = Math.Min(rawEndFrame, totalSourceFrames);
        if (endFrame <= startFrame)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "The cut range is empty.");
        }

        _mode = settings.Mode;
        _startFrame = startFrame;
        _endFrame = endFrame;

        var requestedFadeIn = Math.Clamp(SanitizeDuration(settings.FadeInSeconds), 0, MaxFadeSeconds);
        var requestedFadeOut = Math.Clamp(SanitizeDuration(settings.FadeOutSeconds), 0, MaxFadeSeconds);
        var requestedCrossfade = Math.Clamp(SanitizeDuration(settings.CrossfadeSeconds), 0, MaxCrossfadeSeconds);

        if (_mode == AudioCutMode.KeepSelection)
        {
            _partBFrames = 0;
            _totalOutputFrames = _endFrame - _startFrame;
            _crossfadeFrames = 0;
        }
        else
        {
            var partAFrames = _startFrame;
            var partBFrames = Math.Max(0, totalSourceFrames - _endFrame);
            _partBFrames = partBFrames;

            if (partAFrames + partBFrames <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(settings),
                    "Cannot remove the entire audio track.");
            }

            if (partAFrames > 0 && partBFrames > 0 && requestedCrossfade > 0)
            {
                var maxPossibleCrossfade = Math.Min(partAFrames, partBFrames);
                _crossfadeFrames = (int)Math.Min(
                    (long)Math.Round(requestedCrossfade * sampleRate),
                    Math.Min(maxPossibleCrossfade, int.MaxValue / Math.Max(1, _channels)));
            }
            else
            {
                _crossfadeFrames = 0;
            }

            _totalOutputFrames = partAFrames + partBFrames - _crossfadeFrames;
        }

        var fadeInFrames = (long)Math.Round(requestedFadeIn * sampleRate);
        var fadeOutFrames = (long)Math.Round(requestedFadeOut * sampleRate);

        // If fades would overlap, scale them proportionally so the transition remains smooth.
        var combinedFades = fadeInFrames + fadeOutFrames;
        if (combinedFades > _totalOutputFrames && combinedFades > 0)
        {
            var scale = (double)_totalOutputFrames / combinedFades;
            fadeInFrames = (long)Math.Floor(fadeInFrames * scale);
            fadeOutFrames = (long)Math.Floor(fadeOutFrames * scale);
        }

        _fadeInFrames = fadeInFrames;
        _fadeOutFrames = fadeOutFrames;
        _scratchBuffer = new float[4096 * _channels];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public long TotalOutputFrames => _totalOutputFrames;

    public int Read(Span<float> buffer)
    {
        var alignedCount = buffer.Length - (buffer.Length % _channels);
        if (alignedCount <= 0)
        {
            return 0;
        }

        var slice = buffer[..alignedCount];
        var requestedFrames = alignedCount / _channels;
        var framesRead = _mode == AudioCutMode.KeepSelection
            ? ReadKeepSelection(slice, requestedFrames)
            : ReadRemoveSelection(slice, requestedFrames);

        if (framesRead > 0 && (_fadeInFrames > 0 || _fadeOutFrames > 0))
        {
            ApplyFades(slice, _outputFramesEmitted, framesRead);
        }

        _outputFramesEmitted += framesRead;
        return framesRead * _channels;
    }

    private int ReadKeepSelection(Span<float> buffer, int requestedFrames)
    {
        if (!_skippedPrefix)
        {
            SkipSourceFrames(_startFrame);
            _skippedPrefix = true;
        }

        var remaining = _endFrame - _sourceFramesConsumed;
        if (remaining <= 0)
        {
            return 0;
        }

        var framesToRead = (int)Math.Min(requestedFrames, remaining);
        return ReadSourceFramesExact(buffer, framesToRead);
    }

    private int ReadRemoveSelection(Span<float> buffer, int requestedFrames)
    {
        var totalFramesWritten = 0;

        while (totalFramesWritten < requestedFrames)
        {
            var writeSlice = buffer[(totalFramesWritten * _channels)..];
            var remainingRequest = requestedFrames - totalFramesWritten;

            // Phase 1: Stream Part A up to (startFrame - crossfadeFrames).
            var partADirectEnd = _startFrame - _crossfadeFrames;
            if (_sourceFramesConsumed < partADirectEnd)
            {
                var toRead = (int)Math.Min(remainingRequest, partADirectEnd - _sourceFramesConsumed);
                var read = ReadSourceFramesExact(writeSlice, toRead);
                totalFramesWritten += read;
                if (read < toRead)
                {
                    break;
                }

                continue;
            }

            // If nothing remains after the removed segment, stop right after Part A.
            if (_partBFrames <= 0)
            {
                break;
            }

            // Phase 2: Capture Part A tail (if crossfade > 0) and skip [startFrame .. endFrame).
            if (!_skippedRemovedSegment)
            {
                if (_crossfadeFrames > 0)
                {
                    _crossfadeTailA = new float[_crossfadeFrames * _channels];
                    _crossfadeTailLengthFrames = ReadSourceFramesExact(_crossfadeTailA.AsSpan(), _crossfadeFrames);
                    _crossfadePositionFrames = 0;
                }

                var framesToSkip = _endFrame - _sourceFramesConsumed;
                if (framesToSkip > 0)
                {
                    SkipSourceFrames(framesToSkip);
                }

                _skippedRemovedSegment = true;
            }

            // Phase 3: Equal-power crossfade between tail of Part A and head of Part B.
            if (_crossfadeTailA != null && _crossfadePositionFrames < _crossfadeTailLengthFrames)
            {
                var crossfadeRemaining = _crossfadeTailLengthFrames - _crossfadePositionFrames;
                var toMix = Math.Min(remainingRequest, crossfadeRemaining);
                var partBRead = ReadSourceFramesExact(writeSlice, toMix);

                for (var f = 0; f < toMix; f++)
                {
                    var crossfadeIndex = _crossfadePositionFrames + f;
                    var t = (double)crossfadeIndex / _crossfadeTailLengthFrames;
                    var gainA = (float)Math.Cos(t * Math.PI * 0.5);
                    var gainB = (float)Math.Sin(t * Math.PI * 0.5);

                    var tailBase = crossfadeIndex * _channels;
                    var outBase = f * _channels;

                    for (var ch = 0; ch < _channels; ch++)
                    {
                        var sampleA = _crossfadeTailA[tailBase + ch];
                        var sampleB = f < partBRead ? writeSlice[outBase + ch] : 0f;
                        writeSlice[outBase + ch] = sampleA * gainA + sampleB * gainB;
                    }
                }

                _crossfadePositionFrames += toMix;
                totalFramesWritten += toMix;

                if (_crossfadePositionFrames >= _crossfadeTailLengthFrames)
                {
                    _crossfadeTailA = null;
                }

                continue;
            }

            // Phase 4: Stream the rest of Part B until EOF.
            var readB = ReadSourceFramesExact(writeSlice, remainingRequest);
            totalFramesWritten += readB;
            if (readB == 0)
            {
                break;
            }
        }

        return totalFramesWritten;
    }

    private void ApplyFades(Span<float> buffer, long startOutputFrame, int frameCount)
    {
        var fadeOutStart = _totalOutputFrames - _fadeOutFrames;

        for (var f = 0; f < frameCount; f++)
        {
            var outputFrame = startOutputFrame + f;
            var gain = 1.0f;

            if (_fadeInFrames > 0 && outputFrame < _fadeInFrames)
            {
                var t = (double)outputFrame / _fadeInFrames;
                gain *= (float)(0.5 * (1.0 - Math.Cos(Math.PI * t)));
            }

            if (_fadeOutFrames > 0 && outputFrame >= fadeOutStart)
            {
                var remaining = Math.Max(0, _totalOutputFrames - 1 - outputFrame);
                var t = (double)remaining / _fadeOutFrames;
                gain *= (float)(0.5 * (1.0 - Math.Cos(Math.PI * t)));
            }

            if (gain < 0.99999f)
            {
                var baseIndex = f * _channels;
                for (var ch = 0; ch < _channels; ch++)
                {
                    buffer[baseIndex + ch] *= gain;
                }
            }
        }
    }

    private void SkipSourceFrames(long framesToSkip)
    {
        var remainingSamples = framesToSkip * _channels;

        while (remainingSamples > 0)
        {
            var chunk = (int)Math.Min(remainingSamples, _scratchBuffer.Length);
            var read = _source.Read(_scratchBuffer.AsSpan(0, chunk));
            if (read <= 0)
            {
                break;
            }

            remainingSamples -= read;
            _sourceFramesConsumed += read / _channels;
        }
    }

    private int ReadSourceFramesExact(Span<float> destination, int framesToRead)
    {
        var totalSamplesTarget = framesToRead * _channels;
        var samplesRead = 0;

        while (samplesRead < totalSamplesTarget)
        {
            var read = _source.Read(destination.Slice(samplesRead, totalSamplesTarget - samplesRead));
            if (read <= 0)
            {
                break;
            }

            samplesRead += read;
        }

        var framesRead = samplesRead / _channels;
        _sourceFramesConsumed += framesRead;
        return framesRead;
    }

    private static double SanitizeDuration(double value) =>
        double.IsFinite(value) ? value : 0;
}
