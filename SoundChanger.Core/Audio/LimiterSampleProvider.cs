using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Reference stereo-linked lookahead soft-knee peak limiter (threshold -1 dBFS,
/// knee 6 dB upward from threshold, ratio 12:1, ceiling 0 dBFS, 5 ms lookahead, 100 ms release).
/// Uses a sliding-minimum plus moving-average lookahead envelope so transients stay within
/// 0 dBFS without hard-clipping flat-tops, and passes signals below -1 dBFS bit-exactly.
/// </summary>
public sealed class LimiterSampleProvider : ISampleProvider
{
    private const float ThresholdDb = -1.0f;
    private const float KneeDb = 6.0f;
    private const float Ratio = 12.0f;
    private const float Ceiling = 1.0f;
    private const double LookaheadSeconds = 0.005;
    private const double ReleaseSeconds = 0.100;

    private const float Slope = 1.0f - (1.0f / Ratio);
    private const float KneeEndDb = ThresholdDb + KneeDb;
    private static readonly float ThresholdLinear = MathF.Pow(10f, ThresholdDb / 20f);

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _lookaheadFrames;
    private readonly double _releaseCoefficient;
    private readonly PeakGainSmoothingWindow _smoother;
    private readonly float[] _delayLine;

    private int _delayReadFrame;
    private int _delayWriteFrame;
    private int _bufferedFrames;
    private long _detectorFrames;
    private bool _sourceExhausted;
    private double _gain = 1.0;
    private float[] _readBuffer = [];
    private int _carryoverSamples;

    internal long SafetyClampCount { get; private set; }

    public LimiterSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        if (source.WaveFormat.Channels <= 0)
        {
            throw new ArgumentException("Audio source must have at least one channel.", nameof(source));
        }

        _channels = source.WaveFormat.Channels;
        var sampleRate = Math.Max(1, source.WaveFormat.SampleRate);
        _lookaheadFrames = Math.Max(1, (int)Math.Round(LookaheadSeconds * sampleRate));
        _releaseCoefficient = Math.Exp(-2.2 / (ReleaseSeconds * sampleRate));
        _smoother = new PeakGainSmoothingWindow(_lookaheadFrames);
        _delayLine = new float[_lookaheadFrames * _channels];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(Span<float> buffer)
    {
        if (buffer.Length % _channels != 0)
        {
            throw new ArgumentException(
                $"Buffer length ({buffer.Length}) must be a multiple of the channel count ({_channels}).",
                nameof(buffer));
        }

        var alignedCount = buffer.Length;
        if (alignedCount == 0)
        {
            return 0;
        }

        var written = 0;

        while (written < alignedCount)
        {
            if (!_sourceExhausted)
            {
                var remainingFrames = (alignedCount - written) / _channels;
                var lookaheadShortfall = Math.Max(0, _lookaheadFrames - 1 - _bufferedFrames);
                var framesToPull = remainingFrames + lookaheadShortfall;
                var samplesNeeded = framesToPull * _channels;

                if (_readBuffer.Length < samplesNeeded)
                {
                    Array.Resize(ref _readBuffer, samplesNeeded);
                }

                var toRead = samplesNeeded - _carryoverSamples;
                var read = toRead > 0
                    ? _source.Read(_readBuffer.AsSpan(_carryoverSamples, toRead))
                    : 0;

                if (read == 0)
                {
                    _sourceExhausted = true;
                    _carryoverSamples = 0;
                    continue;
                }

                var totalSamples = _carryoverSamples + read;
                var availableFrames = totalSamples / _channels;
                var consumedSamples = availableFrames * _channels;
                var remainder = totalSamples - consumedSamples;

                for (var frame = 0; frame < availableFrames; frame++)
                {
                    var sourceIndex = frame * _channels;
                    var peak = 0f;
                    for (var channel = 0; channel < _channels; channel++)
                    {
                        var abs = MathF.Abs(_readBuffer[sourceIndex + channel]);
                        if (abs > peak)
                        {
                            peak = abs;
                        }
                    }

                    PushDelayedFrame(_readBuffer.AsSpan(sourceIndex, _channels));
                    AdvanceGain(ComputeRequiredGain(peak));

                    if (_detectorFrames >= _lookaheadFrames)
                    {
                        PopDelayedFrame(buffer.Slice(written, _channels));
                        written += _channels;
                    }
                }

                if (remainder > 0)
                {
                    _readBuffer.AsSpan(consumedSamples, remainder).CopyTo(_readBuffer);
                }

                _carryoverSamples = remainder;
            }
            else
            {
                if (_bufferedFrames == 0)
                {
                    break;
                }

                // Finish filling the initial lookahead window if the entire track was shorter than L frames.
                while (_detectorFrames < _lookaheadFrames - 1)
                {
                    AdvanceGain(1.0);
                }

                AdvanceGain(1.0);
                PopDelayedFrame(buffer.Slice(written, _channels));
                written += _channels;
            }
        }

        return written;
    }

    private void PushDelayedFrame(ReadOnlySpan<float> frame)
    {
        var delayIndex = _delayWriteFrame * _channels;
        frame.CopyTo(_delayLine.AsSpan(delayIndex, _channels));
        _delayWriteFrame++;
        if (_delayWriteFrame == _lookaheadFrames)
        {
            _delayWriteFrame = 0;
        }

        _bufferedFrames++;
    }

    private void PopDelayedFrame(Span<float> destination)
    {
        var delayIndex = _delayReadFrame * _channels;
        var frameGain = (float)_gain;

        for (var channel = 0; channel < _channels; channel++)
        {
            var raw = _delayLine[delayIndex + channel];
            var scaled = frameGain == 1.0f ? raw : raw * frameGain;
            if (MathF.Abs(scaled) > Ceiling + 1e-6f)
            {
                SafetyClampCount++;
            }

            destination[channel] = MathF.Abs(scaled) <= Ceiling
                ? scaled
                : Math.Clamp(scaled, -Ceiling, Ceiling);
        }

        _delayReadFrame++;
        if (_delayReadFrame == _lookaheadFrames)
        {
            _delayReadFrame = 0;
        }

        _bufferedFrames--;
    }

    private void AdvanceGain(double requiredGain)
    {
        _detectorFrames++;
        var targetGain = _smoother.Push(requiredGain);
        if (targetGain < _gain)
        {
            _gain = targetGain;
        }
        else if (_gain < 1.0 || targetGain < 1.0)
        {
            _gain = _releaseCoefficient * _gain + (1.0 - _releaseCoefficient) * targetGain;
            if (targetGain == 1.0 && 1.0 - _gain < 1e-9)
            {
                _gain = 1.0;
            }
        }
    }

    private static double ComputeRequiredGain(float peak)
    {
        if (!float.IsFinite(peak) || peak <= ThresholdLinear)
        {
            return 1.0;
        }

        var levelDb = 20f * MathF.Log10(peak);
        float gainReductionDb;
        if (levelDb < KneeEndDb)
        {
            var delta = levelDb - ThresholdDb;
            gainReductionDb = Slope * (delta * delta) / (2f * KneeDb);
        }
        else
        {
            gainReductionDb = Slope * (levelDb - ThresholdDb - (KneeDb * 0.5f));
        }

        var curveGain = Math.Pow(10.0, -gainReductionDb / 20.0);
        var ceilingGain = (double)Ceiling / peak;
        return Math.Min(1.0, Math.Min(curveGain, ceilingGain));
    }
}
