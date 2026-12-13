using Microsoft.Extensions.Time.Testing;

namespace SoundChanger.Tests.Testing.Fakes;

internal static class TestClock
{
    public static readonly DateTimeOffset DefaultUtcNow = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public static FakeTimeProvider Create(DateTimeOffset? startUtc = null) =>
        new(startUtc ?? DefaultUtcNow);
}
