using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Jobs;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class ProgressEtaEstimatorTests
{
    [Fact]
    public void Estimate_WithholdsDuringWarmupAndInvalidInputs()
    {
        var clock = TestClock.Create();
        var estimator = new ProgressEtaEstimator(clock);

        Assert.Null(estimator.Estimate(double.NaN));
        Assert.Null(estimator.Estimate(double.PositiveInfinity));
        Assert.Null(estimator.Estimate(0.0));
        Assert.Null(estimator.Estimate(0.04));
        Assert.Null(estimator.Estimate(1.0));

        // Enough progress, not enough elapsed time (< 500ms).
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Null(estimator.Estimate(0.25));

        // Enough elapsed time, not enough progress (< 5%).
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Null(estimator.Estimate(0.03));
    }

    [Fact]
    public void Estimate_ComputesSmoothedRemainingTimeAndClampsCeiling()
    {
        var clock = TestClock.Create();
        var estimator = new ProgressEtaEstimator(clock);

        clock.Advance(TimeSpan.FromSeconds(2));
        var first = estimator.Estimate(0.25);
        Assert.NotNull(first);
        Assert.InRange(first.Value.TotalSeconds, 5.9, 6.1);

        // Second observation at same steady pace stays smooth.
        clock.Advance(TimeSpan.FromSeconds(2));
        var second = estimator.Estimate(0.50);
        Assert.NotNull(second);
        Assert.InRange(second.Value.TotalSeconds, 3.9, 4.1);

        // Extremely slow progress clamps at 1 hour ceiling.
        var slowClock = TestClock.Create();
        var slowEstimator = new ProgressEtaEstimator(slowClock);
        slowClock.Advance(TimeSpan.FromMinutes(30));
        var clamped = slowEstimator.Estimate(0.05);
        Assert.Equal(TimeSpan.FromHours(1), clamped);
    }
}
