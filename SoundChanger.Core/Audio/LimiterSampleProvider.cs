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
    private readonly float _slope;
    private readonly float _attackCoeff;
    private readonly float _releaseCoeff;
    private readonly float[] _delayLine;
    private readonly int _delayFrames;
    private int _delayWriteFrame;
    private int _bufferedFrames;
    private bool _sourceExhausted;
    private float _envelope;
    private float _gain = 1.0f;
    private float[] _readBuffer = [];

    public LimiterSampleProvider(
        ISampleProvider source,
        float thresholdDb = DefaultThresholdDb,
        float kneeDb = DefaultKneeDb,
        float ratio = DefaultRatio,
        float attackSeconds = DefaultAttackSeconds,
        float releaseSeconds = DefaultReleaseSeconds)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _thresholdDb = thresholdDb;
        _kneeDb = Math.Max(0f, kneeDb);
        _halfKneeDb = _kneeDb * 0.5f;
        var effectiveRatio = Math.Max(1f, ratio);
        _slope = 1f - 1f / effectiveRatio;

        var sampleRate = Math.Max(1, source.WaveFormat.SampleRate);
        var effectiveAttack = Math.Max(0.0001f, attackSeconds);
        var effectiveRelease = Math.Max(0.001f, releaseSeconds);

        // Exponential coefficients reaching ~90% within the attack/release window.
        _attackCoeff = MathF.Exp(-2.2f / (effectiveAttack * sampleRate));
        _releaseCoeff = MathF.Exp(-2.2f / (effectiveRelease * sampleRate));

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
                var remainingSamples = alignedCount - written;
                var toPull = remainingSamples + (_delayFrames - _bufferedFrames) * _channels;
                if (_readBuffer.Length < toPull)
                {
                    _readBuffer = new float[toPull];
                }

                var read = _source.Read(_readBuffer.AsSpan(0, toPull));
                var readFrames = read / _channels;
                if (readFrames == 0)
                {
                    _sourceExhausted = true;
                    continue;
                }

                for (var frame = 0; frame < readFrames; frame++)
                {
                    var srcIdx = frame * _channels;
                    var peak = 0f;
                    for (var c = 0; c < _channels; c++)
                    {
                        var abs = MathF.Abs(_readBuffer[srcIdx + c]);
                        if (abs > peak)
                        {
                            peak = abs;
                        }
                    }

                    UpdateEnvelopeAndGain(peak);

                    var delayIdx = _delayWriteFrame * _channels;

                    if (_bufferedFrames == _delayFrames)
                    {
                        var frameGain = ComputeSafeFrameGain(delayIdx);
                        for (var c = 0; c < _channels; c++)
                        {
                            buffer[written++] = _delayLine[delayIdx + c] * frameGain;
                        }
                    }
                    else
                    {
                        _bufferedFrames++;
                    }

                    for (var c = 0; c < _channels; c++)
                    {
                        _delayLine[delayIdx + c] = _readBuffer[srcIdx + c];
                    }

                    _delayWriteFrame++;
                    if (_delayWriteFrame == _delayFrames)
                    {
                        _delayWriteFrame = 0;
                    }

                    if (written >= alignedCount)
                    {
                        // Store any remaining pulled frames? We pulled at most remainingSamples + delay shortfall,
                        // so written reaches alignedCount exactly at the final frame.
                        break;
                    }
                }
            }
            else
            {
                if (_bufferedFrames == 0)
                {
                    break;
                }

                // Flush remaining lookahead frames using the oldest slot in the ring buffer.
                var readFrame = (_delayWriteFrame - _bufferedFrames + _delayFrames) % _delayFrames;
                var delayIdx = readFrame * _channels;

                UpdateEnvelopeAndGain(0f);
                var frameGain = ComputeSafeFrameGain(delayIdx);
                for (var c = 0; c < _channels; c++)
                {
                    buffer[written++] = _delayLine[delayIdx + c] * frameGain;
                }

                _bufferedFrames--;
            }
        }

        return written;
    }

    private void UpdateEnvelopeAndGain(float peak)
    {
        // Track the true peak instantaneously on attack so fast waveforms (e.g. 440 Hz+)
        // aren't underestimated by averaging; smooth the gain reduction across the
        // lookahead attack window so transients stay musical and never flat-top clip.
        _envelope = peak > _envelope
            ? peak
            : _releaseCoeff * _envelope + (1f - _releaseCoeff) * peak;

        var targetGain = ComputeTargetGain(_envelope);
        var gainCoeff = targetGain < _gain ? _attackCoeff : _releaseCoeff;
        _gain = gainCoeff * _gain + (1f - gainCoeff) * targetGain;
    }

    private float ComputeTargetGain(float level)
    {
        if (level <= EnvelopeFloor)
        {
            return 1.0f;
        }

        var levelDb = 20f * MathF.Log10(level);
        var kneeStart = _thresholdDb - _halfKneeDb;

        if (levelDb <= kneeStart)
        {
            return 1.0f;
        }

        float gainReductionDb;
        if (_kneeDb > 0f && levelDb < _thresholdDb + _halfKneeDb)
        {
            var delta = levelDb - kneeStart;
            gainReductionDb = _slope * (delta * delta) / (2f * _kneeDb);
        }
        else
        {
            gainReductionDb = _slope * (levelDb - _thresholdDb);
        }

        return MathF.Pow(10f, -gainReductionDb / 20f);
    }

    private float ComputeSafeFrameGain(int delayIdx)
    {
        var delayedPeak = 0f;
        for (var c = 0; c < _channels; c++)
        {
            var abs = MathF.Abs(_delayLine[delayIdx + c]);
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
