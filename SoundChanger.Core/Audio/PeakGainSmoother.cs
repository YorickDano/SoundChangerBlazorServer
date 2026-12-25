namespace SoundChanger.Core.Audio;

/// <summary>
/// Shared lookahead gain smoother: sliding minimum over <c>W</c> frames (monotonic deque,
/// O(1) amortized) followed by a <c>W</c>-frame moving average. Guarantees that when paired
/// with a <c>W - 1</c> frame lookahead delay (or centered over an offline splice buffer),
/// every output frame receives gain &lt;= its required ceiling gain without hard clipping.
/// </summary>
internal sealed class PeakGainSmoothingWindow
{
    private const int SumRecalcInterval = 65_536;

    private readonly int _windowFrames;
    private readonly long[] _dequeIndices;
    private readonly double[] _dequeValues;
    private int _dequeHead;
    private int _dequeTail;
    private int _dequeCount;

    private readonly double[] _avgRing;
    private int _avgPos;
    private double _avgSum;
    private int _nonUnityCount;
    private long _stepIndex;

    public PeakGainSmoothingWindow(int windowFrames)
    {
        _windowFrames = Math.Max(1, windowFrames);
        _dequeIndices = new long[_windowFrames];
        _dequeValues = new double[_windowFrames];
        _avgRing = new double[_windowFrames];
        Array.Fill(_avgRing, 1.0);
        _avgSum = _windowFrames;
    }

    public double Push(double requiredGain)
    {
        var index = _stepIndex++;
        var clamped = Math.Clamp(requiredGain, 0.0, 1.0);

        // Evict entries outside [index - _windowFrames + 1, index].
        var expiredThreshold = index - _windowFrames;
        while (_dequeCount > 0 && _dequeIndices[_dequeHead] <= expiredThreshold)
        {
            _dequeHead++;
            if (_dequeHead == _windowFrames)
            {
                _dequeHead = 0;
            }

            _dequeCount--;
        }

        // Maintain ascending values so the head is always the window minimum.
        while (_dequeCount > 0)
        {
            var last = _dequeTail - 1;
            if (last < 0)
            {
                last += _windowFrames;
            }

            if (_dequeValues[last] >= clamped)
            {
                _dequeTail = last;
                _dequeCount--;
            }
            else
            {
                break;
            }
        }

        _dequeIndices[_dequeTail] = index;
        _dequeValues[_dequeTail] = clamped;
        _dequeTail++;
        if (_dequeTail == _windowFrames)
        {
            _dequeTail = 0;
        }

        _dequeCount++;

        var hold = _dequeValues[_dequeHead];

        var outgoing = _avgRing[_avgPos];
        if (outgoing < 1.0)
        {
            _nonUnityCount--;
        }

        if (hold < 1.0)
        {
            _nonUnityCount++;
        }

        _avgRing[_avgPos] = hold;
        _avgPos++;
        if (_avgPos == _windowFrames)
        {
            _avgPos = 0;
        }

        if (_nonUnityCount == 0)
        {
            _avgSum = _windowFrames;
            return 1.0;
        }

        _avgSum += hold - outgoing;
        if ((index & (SumRecalcInterval - 1)) == 0)
        {
            double recomputed = 0.0;
            for (var i = 0; i < _windowFrames; i++)
            {
                recomputed += _avgRing[i];
            }

            _avgSum = recomputed;
        }

        var smoothed = _avgSum / _windowFrames;
        return smoothed < 1.0 ? smoothed : 1.0;
    }
}

/// <summary>
/// Applies zero-latency centered peak limiting in-place to an interleaved audio splice buffer
/// so equal-power crossfades never exceed unity while leaving surrounding samples untouched.
/// </summary>
internal static class PeakGainSmoother
{
    private const float Ceiling = 1.0f;

    public static void ApplyInPlace(Span<float> interleaved, int channels, int windowFrames)
    {
        if (channels <= 0 || interleaved.Length < channels)
        {
            return;
        }

        var totalFrames = interleaved.Length / channels;
        var hasOvershoot = false;
        for (var i = 0; i < totalFrames * channels; i++)
        {
            if (MathF.Abs(interleaved[i]) > Ceiling)
            {
                hasOvershoot = true;
                break;
            }
        }

        if (!hasOvershoot)
        {
            return;
        }

        var w = Math.Max(1, windowFrames);
        var smoother = new PeakGainSmoothingWindow(w);

        // Pre-fill W - 1 frames so output frame m uses hold[m .. m + W - 1],
        // giving symmetric support [m - W + 1, m + W - 1] with smooth <= req[m].
        var prefillFrames = Math.Min(w - 1, totalFrames);
        for (var f = 0; f < prefillFrames; f++)
        {
            smoother.Push(ComputeRequiredGain(interleaved, f, channels));
        }

        for (var pad = prefillFrames; pad < w - 1; pad++)
        {
            smoother.Push(1.0);
        }

        for (var m = 0; m < totalFrames; m++)
        {
            var lookaheadIndex = m + w - 1;
            var req = lookaheadIndex < totalFrames
                ? ComputeRequiredGain(interleaved, lookaheadIndex, channels)
                : 1.0;

            var gain = (float)smoother.Push(req);
            var frameBase = m * channels;
            for (var ch = 0; ch < channels; ch++)
            {
                interleaved[frameBase + ch] = Math.Clamp(interleaved[frameBase + ch] * gain, -Ceiling, Ceiling);
            }
        }
    }

    private static double ComputeRequiredGain(ReadOnlySpan<float> interleaved, int frame, int channels)
    {
        var frameBase = frame * channels;
        var peak = 0f;
        for (var ch = 0; ch < channels; ch++)
        {
            var abs = MathF.Abs(interleaved[frameBase + ch]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return peak > Ceiling ? (double)Ceiling / peak : 1.0;
    }
}
