using System.Net;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Security;

public class ActionRateLimiterTests
{
    private static ActionRateLimiter CreateLimiter(int permitLimit, bool enabled = true) =>
        new(Options.Create(new RateLimitOptions
        {
            Enabled = enabled,
            Search = new RateLimitRule { PermitLimit = permitLimit, WindowSeconds = 600 }
        }));

    private static UserContextSnapshot Guest(string? clientIp) =>
        new(WorkspaceKey.CreateGuest(), null, false, null, null, null, ClientIp: clientIp);

    private static UserContextSnapshot User(string userId, string? clientIp = "203.0.113.7") =>
        new(WorkspaceKey.ForUser(userId), userId, true, null, null, null, ClientIp: clientIp);

    [Fact]
    public void EnsureAllowed_ThrowsWithRetryAfterOncePermitsAreUsed()
    {
        using var limiter = CreateLimiter(permitLimit: 2);
        var caller = Guest("198.51.100.1");

        limiter.EnsureAllowed(RateLimitedAction.Search, caller);
        limiter.EnsureAllowed(RateLimitedAction.Search, caller);

        var ex = Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, caller));
        Assert.NotNull(ex.RetryAfter);
        Assert.StartsWith("Too many requests", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureAllowed_GuestsShareTheLimitOfTheirClientIp()
    {
        using var limiter = CreateLimiter(permitLimit: 1);

        // A fresh guest cookie does not reset the limit for the same address.
        limiter.EnsureAllowed(RateLimitedAction.Search, Guest("198.51.100.1"));
        Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, Guest("198.51.100.1")));

        limiter.EnsureAllowed(RateLimitedAction.Search, Guest("198.51.100.2"));
    }

    [Fact]
    public void EnsureAllowed_SignedInUsersAreLimitedPerAccountNotPerIp()
    {
        using var limiter = CreateLimiter(permitLimit: 1);

        limiter.EnsureAllowed(RateLimitedAction.Search, User("google:a"));
        limiter.EnsureAllowed(RateLimitedAction.Search, User("google:b"));

        Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, User("google:a", clientIp: "192.0.2.50")));
    }

    [Fact]
    public void EnsureAllowed_ActionsHaveIndependentBudgets()
    {
        using var limiter = CreateLimiter(permitLimit: 1);
        var caller = Guest("198.51.100.1");

        limiter.EnsureAllowed(RateLimitedAction.Search, caller);
        limiter.EnsureAllowed(RateLimitedAction.Upload, caller);
    }

    [Fact]
    public void EnsureAllowed_DisabledNeverThrows()
    {
        using var limiter = CreateLimiter(permitLimit: 1, enabled: false);
        var caller = Guest("198.51.100.1");

        for (var i = 0; i < 5; i++)
        {
            limiter.EnsureAllowed(RateLimitedAction.Search, caller);
        }
    }

    [Fact]
    public void GetPartitionKey_FallsBackToWorkspaceWithoutClientIp()
    {
        var guest = Guest(clientIp: null);

        Assert.Equal("ws:" + guest.WorkspaceKey, ActionRateLimiter.GetPartitionKey(guest));
    }

    [Theory]
    [InlineData("198.51.100.9", "198.51.100.9")]
    [InlineData("::ffff:198.51.100.9", "198.51.100.9")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    public void ToRateLimitPartition_GroupsIpv6ByPrefix(string address, string expected)
    {
        Assert.Equal(expected, WorkspaceIdentityMiddleware.ToRateLimitPartition(IPAddress.Parse(address)));
    }

    [Fact]
    public void RateLimitOptions_IsValid_RejectsInvalidRulesWhenEnabled()
    {
        Assert.True(new RateLimitOptions().IsValid(out _));
        Assert.True(new RateLimitOptions { Enabled = false, Search = new RateLimitRule { PermitLimit = 0, WindowSeconds = 0 } }.IsValid(out _));

        Assert.False(new RateLimitOptions { Search = new RateLimitRule { PermitLimit = 0, WindowSeconds = 60 } }.IsValid(out _));
        Assert.False(new RateLimitOptions { Upload = new RateLimitRule { PermitLimit = 5, WindowSeconds = 0 } }.IsValid(out _));
    }

    [Fact]
    public void EnsureAllowed_HandlesManyDistinctCallersWithoutThrowing()
    {
        using var limiter = CreateLimiter(permitLimit: 1);

        for (var i = 0; i < 100; i++)
        {
            limiter.EnsureAllowed(RateLimitedAction.Search, Guest($"198.51.100.{i}"));
        }
    }
}
