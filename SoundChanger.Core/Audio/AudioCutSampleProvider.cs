using NAudio.Wave;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Sample-accurate streaming audio cutter that supports both keeping a selected
/// segment (trim) and removing a selected segment (cut-out + stitch), with smooth
/// raised-cosine fade-in/fade-out and equal-power splice crossfading.
/// When <see cref="AudioCutMode.RemoveSelection"/> has fade-out enabled, output is capped at
/// the planned duration derived from <c>sourceDuration</c> so an over-length decode never
/// produces trailing silence; if actual decode is shorter than probed duration, fade-out
/// ends at EOF.
/// </summary>
public sealed class AudioCutSampleProvider : ISampleProvider
{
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

    private const double SpliceLimiterWindowSeconds = 0.005;

    private long _sourceSamplesConsumed;
    private long _outputFramesEmitted;
    private bool _skippedPrefix;
    private bool _skippedRemovedSegment;
    private float[]? _crossfadeMixBuffer;
    private int _crossfadeLengthFrames;
    private int _crossfadePositionFrames;
    private readonly float[] _scratchBuffer;

    private long SourceFramesConsumed => _sourceSamplesConsumed / _channels;

    public AudioCutSampleProvider(
        ISampleProvider source,
        TimeSpan sourceDuration,
        AudioCutSettings settings,
        TimeSpan initialSourceOffset = default)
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

        if (!settings.HasValidRange)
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

            if (partAFrames > 0 && partBFrames > 0 && settings.CrossfadeSeconds > 0)
            {
                var maxPossibleCrossfade = Math.Min(partAFrames, partBFrames);
                _crossfadeFrames = (int)Math.Min(
                    (long)Math.Round(settings.CrossfadeSeconds * sampleRate),
                    maxPossibleCrossfade);
            }
            else
            {
                _crossfadeFrames = 0;
            }

            _totalOutputFrames = partAFrames + partBFrames - _crossfadeFrames;
        }

        var fadeInFrames = (long)Math.Round(settings.FadeInSeconds * sampleRate);
        var fadeOutFrames = (long)Math.Round(settings.FadeOutSeconds * sampleRate);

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

        if (initialSourceOffset > TimeSpan.Zero)
        {
            var preSkippedFrames = Math.Min(
                _mode == AudioCutMode.KeepSelection ? _startFrame : totalSourceFrames,
                (long)Math.Round(initialSourceOffset.TotalSeconds * sampleRate));
            _sourceSamplesConsumed = Math.Max(0, preSkippedFrames) * _channels;
        }
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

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
            var remainingPrefix = _startFrame - SourceFramesConsumed;
            if (remainingPrefix > 0)
            {
                SkipSourceFrames(remainingPrefix);
            }

            _skippedPrefix = true;
        }

        var remaining = _endFrame - SourceFramesConsumed;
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
            if (SourceFramesConsumed < partADirectEnd)
            {
                var toRead = (int)Math.Min(remainingRequest, partADirectEnd - SourceFramesConsumed);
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

            // Phase 2: Capture Part A tail (if crossfade > 0), skip [startFrame .. endFrame),
            // mix with Part B head, and apply splice-only peak limiting in-place.
            if (!_skippedRemovedSegment)
            {
                float[]? tailA = null;
                var tailLengthFrames = 0;
                if (_crossfadeFrames > 0)
                {
                    tailA = new float[_crossfadeFrames * _channels];
                    tailLengthFrames = ReadSourceFramesExact(tailA.AsSpan(), _crossfadeFrames);
                }

                var framesToSkip = _endFrame - SourceFramesConsumed;
                if (framesToSkip > 0)
                {
                    SkipSourceFrames(framesToSkip);
                }

                if (tailA is not null && tailLengthFrames > 0)
                {
                    var headB = new float[tailLengthFrames * _channels];
                    var headBFrames = ReadSourceFramesExact(headB.AsSpan(), tailLengthFrames);

                    for (var f = 0; f < tailLengthFrames; f++)
                    {
                        var t = (double)f / tailLengthFrames;
                        var gainA = (float)Math.Cos(t * Math.PI * 0.5);
                        var gainB = (float)Math.Sin(t * Math.PI * 0.5);

                        var baseIndex = f * _channels;
                        for (var ch = 0; ch < _channels; ch++)
                        {
                            var sampleA = tailA[baseIndex + ch];
                            var sampleB = f < headBFrames ? headB[baseIndex + ch] : 0f;
                            tailA[baseIndex + ch] = sampleA * gainA + sampleB * gainB;
                        }
                    }

                    var windowFrames = Math.Max(1, (int)Math.Round(SpliceLimiterWindowSeconds * WaveFormat.SampleRate));
                    PeakGainSmoother.ApplyInPlace(tailA.AsSpan(0, tailLengthFrames * _channels), _channels, windowFrames);

                    _crossfadeMixBuffer = tailA;
                    _crossfadeLengthFrames = tailLengthFrames;
                    _crossfadePositionFrames = 0;
                }

                _skippedRemovedSegment = true;
            }

            // Phase 3: Stream the mixed, splice-limited crossfade buffer.
            if (_crossfadeMixBuffer is not null && _crossfadePositionFrames < _crossfadeLengthFrames)
            {
                var crossfadeRemaining = _crossfadeLengthFrames - _crossfadePositionFrames;
                var toCopy = Math.Min(remainingRequest, crossfadeRemaining);
                _crossfadeMixBuffer
                    .AsSpan(_crossfadePositionFrames * _channels, toCopy * _channels)
                    .CopyTo(writeSlice);

                _crossfadePositionFrames += toCopy;
                totalFramesWritten += toCopy;

                if (_crossfadePositionFrames >= _crossfadeLengthFrames)
                {
                    _crossfadeMixBuffer = null;
                }

                continue;
            }

            // Phase 4: Stream the rest of Part B. Cap to planned length when fade-out is enabled
            // so an over-length decode never emits trailing silence past zero gain.
            var framesToRead = remainingRequest;
            if (_fadeOutFrames > 0)
            {
                var plannedRemaining = _totalOutputFrames - (_outputFramesEmitted + totalFramesWritten);
                if (plannedRemaining <= 0)
                {
                    break;
                }

                framesToRead = (int)Math.Min(remainingRequest, plannedRemaining);
            }

            var readB = ReadSourceFramesExact(writeSlice, framesToRead);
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
        var targetSamples = (_sourceSamplesConsumed + framesToSkip * _channels);
        // Snap target to a frame boundary in case any prior read ended mid-frame.
        targetSamples -= targetSamples % _channels;

        while (_sourceSamplesConsumed < targetSamples)
        {
            var remaining = targetSamples - _sourceSamplesConsumed;
            var chunk = (int)Math.Min(remaining, _scratchBuffer.Length);
            if (chunk >= _channels)
            {
                chunk -= chunk % _channels;
            }

            var read = _source.Read(_scratchBuffer.AsSpan(0, chunk));
            if (read <= 0)
            {
                break;
            }

            _sourceSamplesConsumed += read;
        }
    }

    private int ReadSourceFramesExact(Span<float> destination, int framesToRead)
    {
        var totalSamplesTarget = framesToRead * _channels;
        var samplesRead = 0;

        while (samplesRead < totalSamplesTarget)
        {
            var remaining = totalSamplesTarget - samplesRead;
            var read = _source.Read(destination.Slice(samplesRead, remaining));
            if (read <= 0)
            {
                break;
            }

            samplesRead += read;
        }

        _sourceSamplesConsumed += samplesRead;
        return samplesRead / _channels;
    }
}
