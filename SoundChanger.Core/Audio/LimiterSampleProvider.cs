using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Stereo-linked soft-knee peak limiter matching the Web Audio
/// <c>DynamicsCompressorNode</c> used in the Studio live preview
/// (threshold -1 dB, knee 6 dB, ratio 12:1, attack 3 ms, release 100 ms).
/// Prevents hard-clipping distortion when Volume &gt; 1 or Bass boost pushes peaks over 0 dBFS.
/// </summary>
public sealed class LimiterSampleProvider : ISampleProvider
{
    public const float DefaultThresholdDb = -1.0f;
    public const float DefaultKneeDb = 6.0f;
    public const float DefaultRatio = 12.0f;
    public const float DefaultAttackSeconds = 0.003f;
    public const float DefaultReleaseSeconds = 0.100f;

    private const float EnvelopeFloor = 1e-9f;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly float _thresholdDb;
    private readonly float _kneeDb;
    private readonly float _halfKneeDb;
    private readonly float _kneeStartDb;
    private readonly float _kneeEndDb;
    private readonly float _kneeStartLinear;
    private readonly float _slope;
    private readonly float _attackCoefficient;
    private readonly float _releaseCoefficient;
    private readonly float[] _delayLine;
    private readonly int _delayFrames;
    private int _delayReadFrame;
    private int _delayWriteFrame;
    private int _bufferedFrames;
    private bool _sourceExhausted;
    private float _envelope;
    private float _gain = 1.0f;
    private float[] _readBuffer = [];
    private int _carryoverSamples;

    public LimiterSampleProvider(
        ISampleProvider source,
        float thresholdDb = DefaultThresholdDb,
        float kneeDb = DefaultKneeDb,
        float ratio = DefaultRatio,
        float attackSeconds = DefaultAttackSeconds,
        float releaseSeconds = DefaultReleaseSeconds)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        if (source.WaveFormat.Channels <= 0)
        {
            throw new ArgumentException("Audio source must have at least one channel.", nameof(source));
        }

        _channels = source.WaveFormat.Channels;
        _thresholdDb = thresholdDb;
        _kneeDb = Math.Max(0f, kneeDb);
        _halfKneeDb = _kneeDb * 0.5f;
        _kneeStartDb = _thresholdDb - _halfKneeDb;
        _kneeEndDb = _thresholdDb + _halfKneeDb;
        _kneeStartLinear = MathF.Pow(10f, _kneeStartDb / 20f);
        var effectiveRatio = Math.Max(1f, ratio);
        _slope = 1f - 1f / effectiveRatio;

        var sampleRate = Math.Max(1, source.WaveFormat.SampleRate);
        var effectiveAttack = Math.Max(0.0001f, attackSeconds);
        var effectiveRelease = Math.Max(0.001f, releaseSeconds);

        // Exponential coefficients reaching ~90% within the attack/release window.
        _attackCoefficient = MathF.Exp(-2.2f / (effectiveAttack * sampleRate));
        _releaseCoefficient = MathF.Exp(-2.2f / (effectiveRelease * sampleRate));

        _delayFrames = Math.Max(1, (int)MathF.Round(effectiveAttack * sampleRate));
        _delayLine = new float[_delayFrames * _channels];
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
                var delayShortfall = _delayFrames - _bufferedFrames;
                var framesToPull = remainingFrames + delayShortfall;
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

                    UpdateEnvelopeAndGain(peak);

                    if (_bufferedFrames == _delayFrames)
                    {
                        PopDelayedFrame(buffer.Slice(written, _channels));
                        written += _channels;
                    }

                    PushDelayedFrame(_readBuffer.AsSpan(sourceIndex, _channels));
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

                UpdateEnvelopeAndGain(0f);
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
        _delayWriteFrame = (_delayWriteFrame + 1) % _delayFrames;
        _bufferedFrames++;
    }

    private void PopDelayedFrame(Span<float> destination)
    {
        var delayIndex = _delayReadFrame * _channels;
        var frameGain = ComputeSafeFrameGain(delayIndex);
        for (var channel = 0; channel < _channels; channel++)
        {
            destination[channel] = Math.Clamp(_delayLine[delayIndex + channel] * frameGain, -1f, 1f);
        }

        _delayReadFrame = (_delayReadFrame + 1) % _delayFrames;
        _bufferedFrames--;
    }

    private void UpdateEnvelopeAndGain(float peak)
    {
        // Track the true peak instantaneously on attack so fast waveforms (e.g. 440 Hz+)
        // aren't underestimated by averaging; smooth the gain reduction across the
        // lookahead attack window so transients stay musical and never flat-top clip.
        _envelope = peak > _envelope
            ? peak
            : _releaseCoefficient * _envelope + (1f - _releaseCoefficient) * peak;

        var targetGain = ComputeTargetGain(_envelope);
        var gainCoefficient = targetGain < _gain ? _attackCoefficient : _releaseCoefficient;
        _gain = gainCoefficient * _gain + (1f - gainCoefficient) * targetGain;
    }

    private float ComputeTargetGain(float level)
    {
        if (level <= _kneeStartLinear || level <= EnvelopeFloor)
        {
            return 1.0f;
        }

        var levelDb = 20f * MathF.Log10(level);

        float gainReductionDb;
        if (_kneeDb > 0f && levelDb < _kneeEndDb)
        {
            var delta = levelDb - _kneeStartDb;
            gainReductionDb = _slope * (delta * delta) / (2f * _kneeDb);
        }
        else
        {
            gainReductionDb = _slope * (levelDb - _thresholdDb);
        }

        return MathF.Pow(10f, -gainReductionDb / 20f);
    }

    private float ComputeSafeFrameGain(int delayIndex)
    {
        var delayedPeak = 0f;
        for (var channel = 0; channel < _channels; channel++)
        {
            var abs = MathF.Abs(_delayLine[delayIndex + channel]);
            if (abs > delayedPeak)
            {
                delayedPeak = abs;
            }
        }

        var gain = _gain;
        if (delayedPeak * gain > 1.0f && delayedPeak > EnvelopeFloor)
        {
            // Keep stereo channels scaled identically without hard-clipping transients.
            gain = 1.0f / delayedPeak;
        }

        return gain;
    }
}
