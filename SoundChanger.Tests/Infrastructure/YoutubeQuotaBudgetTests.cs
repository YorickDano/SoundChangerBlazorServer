using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeQuotaBudgetTests
{
    [Fact]
    public void EnsureSearchBudgetAndConsume_BlocksOnceDailyLimitReached()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 18, 0, 0, TimeSpan.Zero));
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 200, clock);

        budget.EnsureSearchBudgetAndConsume();
        budget.EnsureSearchBudgetAndConsume();
        Assert.Equal(200, budget.UnitsUsedToday);
        Assert.Equal(0, budget.RemainingUnits);

        var ex = Assert.Throws<UserFacingException>(() => budget.EnsureSearchBudgetAndConsume());
        Assert.Contains("daily YouTube search quota", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnsureSearchBudgetAndConsume_ResetsAtMidnightPacificTime()
    {
        // 2026-01-15 07:59:00 UTC is 2026-01-14 23:59:00 PST (UTC-8).
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 15, 7, 59, 0, TimeSpan.Zero));
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 100, clock);

        budget.EnsureSearchBudgetAndConsume();
        Assert.Throws<UserFacingException>(() => budget.EnsureSearchBudgetAndConsume());

        // Advance 2 minutes past midnight Pacific -> 2026-01-15 00:01:00 PST.
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(0, budget.UnitsUsedToday);
        Assert.Equal(100, budget.RemainingUnits);
        budget.EnsureSearchBudgetAndConsume();
        Assert.Equal(100, budget.UnitsUsedToday);
    }

    [Fact]
    public void EnsureSearchBudgetAndConsume_DisabledWhenZero()
    {
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, TimeProvider.System);

        for (var i = 0; i < 20; i++)
        {
            budget.EnsureSearchBudgetAndConsume();
        }

        Assert.Equal(int.MaxValue, budget.RemainingUnits);
    }

    [Fact]
    public void MarkExhausted_BlocksUntilPacificMidnight_EvenWhenBudgetDisabled()
    {
        // 2026-01-15 07:59:00 UTC is 2026-01-14 23:59:00 PST (UTC-8).
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 15, 7, 59, 0, TimeSpan.Zero));
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, clock);

        Assert.True(budget.MarkExhaustedUntilReset());

        Assert.Throws<UserFacingException>(() => budget.ThrowIfExhausted());
        Assert.Throws<UserFacingException>(() => budget.EnsureSearchBudgetAndConsume());

        // Advance 2 minutes past midnight Pacific -> 2026-01-15 00:01:00 PST.
        clock.Advance(TimeSpan.FromMinutes(2));

        budget.ThrowIfExhausted();
        budget.EnsureSearchBudgetAndConsume();
    }

    [Fact]
    public void MarkExhausted_ReturnsTrueOncePerDay()
    {
        // 2026-01-15 07:59:00 UTC is 2026-01-14 23:59:00 PST (UTC-8).
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 15, 7, 59, 0, TimeSpan.Zero));
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 100, clock);

        Assert.True(budget.MarkExhaustedUntilReset());
        Assert.False(budget.MarkExhaustedUntilReset());

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(budget.MarkExhaustedUntilReset());
        Assert.False(budget.MarkExhaustedUntilReset());
    }
}
