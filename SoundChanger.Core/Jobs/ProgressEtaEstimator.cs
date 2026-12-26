namespace SoundChanger.Core.Jobs;

/// <summary>
/// Smoothed remaining-time estimator for streaming audio renders and conversions.
/// Withholds estimates during early warm-up to avoid noisy spikes and clamps
/// results to a sane ceiling.
/// </summary>
public sealed class ProgressEtaEstimator
{
    private const double MinWarmupFraction = 0.05;
    private const double SmoothingAlpha = 0.30;
    private static readonly TimeSpan MinWarmupElapsed = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxReportedEta = TimeSpan.FromHours(1);

    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedUtc;
    private double? _smoothedRatePerSecond;

    public ProgressEtaEstimator(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startedUtc = _timeProvider.GetUtcNow();
    }

    public TimeSpan? Estimate(double fraction)
    {
        if (!double.IsFinite(fraction) || fraction < MinWarmupFraction || fraction >= 1.0)
        {
            return null;
        }

        var elapsed = _timeProvider.GetUtcNow() - _startedUtc;
        if (elapsed < MinWarmupElapsed)
        {
            return null;
        }

        var elapsedSeconds = elapsed.TotalSeconds;
        if (elapsedSeconds <= 0)
        {
            return null;
        }

        var currentRate = fraction / elapsedSeconds;
        if (!double.IsFinite(currentRate) || currentRate <= 0)
        {
            return null;
        }

        _smoothedRatePerSecond = _smoothedRatePerSecond is { } previous
            ? (previous * (1.0 - SmoothingAlpha)) + (currentRate * SmoothingAlpha)
            : currentRate;

        var remainingSeconds = (1.0 - fraction) / _smoothedRatePerSecond.Value;
        if (!double.IsFinite(remainingSeconds) || remainingSeconds <= 0)
        {
            return TimeSpan.Zero;
        }

        var clampedSeconds = Math.Min(remainingSeconds, MaxReportedEta.TotalSeconds);
        return TimeSpan.FromSeconds(clampedSeconds);
    }
}
