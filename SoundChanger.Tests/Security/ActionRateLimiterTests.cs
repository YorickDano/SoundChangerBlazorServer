using System.Net;
using Microsoft.Extensions.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class ActionRateLimiterTests
{
    private static ActionRateLimiter CreateLimiter(int permitLimit, bool enabled = true) =>
        new(Options.Create(new RateLimitOptions
        {
            Enabled = enabled,
            Search = new RateLimitRule { PermitLimit = permitLimit, WindowSeconds = 600 },
            GuestSearch = new RateLimitRule { PermitLimit = permitLimit, WindowSeconds = 600 }
        }));

    [Fact]
    public void EnsureAllowed_ThrowsWithRetryAfterOncePermitsAreUsed()
    {
        using var limiter = CreateLimiter(permitLimit: 2);
        var caller = TestUsers.GuestSnapshot("198.51.100.1");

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

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.1"));
        Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.1")));

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.2"));
    }

    [Fact]
    public void EnsureAllowed_SignedInUsersAreLimitedPerAccountNotPerIp()
    {
        using var limiter = CreateLimiter(permitLimit: 1);

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.UserSnapshot("google:a"));
        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.UserSnapshot("google:b"));

        Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.UserSnapshot("google:a", clientIp: "192.0.2.50")));
    }

    [Fact]
    public void EnsureAllowed_ActionsHaveIndependentBudgets()
    {
        using var limiter = CreateLimiter(permitLimit: 1);
        var caller = TestUsers.GuestSnapshot("198.51.100.1");

        limiter.EnsureAllowed(RateLimitedAction.Search, caller);
        limiter.EnsureAllowed(RateLimitedAction.Upload, caller);
    }

    [Fact]
    public void EnsureAllowed_DisabledNeverThrows()
    {
        using var limiter = CreateLimiter(permitLimit: 1, enabled: false);
        var caller = TestUsers.GuestSnapshot("198.51.100.1");

        for (var i = 0; i < 5; i++)
        {
            limiter.EnsureAllowed(RateLimitedAction.Search, caller);
        }
    }

    [Fact]
    public void GetCallerKey_CollapsesMissingClientIpIntoSharedBucket()
    {
        var guestA = TestUsers.GuestSnapshot(clientIp: null);
        var guestB = TestUsers.GuestSnapshot(clientIp: null);

        Assert.Equal(ActionRateLimiter.UnknownIpCallerKey, ActionRateLimiter.GetCallerKey(guestA));
        Assert.Equal(ActionRateLimiter.GetCallerKey(guestA), ActionRateLimiter.GetCallerKey(guestB));
    }

    [Theory]
    [InlineData("198.51.100.9", "198.51.100.9")]
    [InlineData("::ffff:198.51.100.9", "198.51.100.9")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1::/56")]
    [InlineData("2001:db8:1:ff::1", "2001:db8:1::/56")]
    public void NormalizeClientIp_GroupsIpv6By56Prefix(string address, string expected)
    {
        Assert.Equal(expected, WorkspaceIdentityMiddleware.NormalizeClientIp(IPAddress.Parse(address)));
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
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot($"198.51.100.{i}"));
        }
    }

    [Fact]
    public void EnsureAllowed_StillEnforcesLimitAfterCacheReachesCapacity()
    {
        using var limiter = new ActionRateLimiter(
            Options.Create(new RateLimitOptions
            {
                Enabled = true,
                Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 },
                GuestSearch = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 }
            }),
            maxCallersPerAction: 4);

        for (var i = 0; i < 10; i++)
        {
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot($"198.51.100.{i}"));
        }

        var latestCaller = TestUsers.GuestSnapshot("198.51.100.99");
        limiter.EnsureAllowed(RateLimitedAction.Search, latestCaller);
        Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, latestCaller));
    }

    [Fact]
    public void RateLimitExceededException_UsesSingularSecondForOneSecond()
    {
        var ex = new RateLimitExceededException(TimeSpan.FromMilliseconds(500));
        Assert.Contains("in 1 second.", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureAllowed_GuestSearchUsesStricterRuleThanSignedInSearch()
    {
        using var limiter = new ActionRateLimiter(Options.Create(new RateLimitOptions
        {
            Enabled = true,
            Search = new RateLimitRule { PermitLimit = 4, WindowSeconds = 600 },
            GuestSearch = new RateLimitRule { PermitLimit = 2, WindowSeconds = 600 }
        }));

        var guest = TestUsers.GuestSnapshot("198.51.100.77");
        limiter.EnsureAllowed(RateLimitedAction.Search, guest);
        limiter.EnsureAllowed(RateLimitedAction.Search, guest);
        Assert.Throws<RateLimitExceededException>(() => limiter.EnsureAllowed(RateLimitedAction.Search, guest));

        var user = TestUsers.UserSnapshot("google:power-user", clientIp: "198.51.100.77");
        for (var i = 0; i < 4; i++)
        {
            limiter.EnsureAllowed(RateLimitedAction.Search, user);
        }

        Assert.Throws<RateLimitExceededException>(() => limiter.EnsureAllowed(RateLimitedAction.Search, user));
    }

    [Fact]
    public void EnsureAllowed_EnforcesGlobalActionCapAcrossDistinctCallers()
    {
        using var limiter = new ActionRateLimiter(Options.Create(new RateLimitOptions
        {
            Enabled = true,
            Search = new RateLimitRule { PermitLimit = 10, WindowSeconds = 600 },
            GuestSearch = new RateLimitRule { PermitLimit = 10, WindowSeconds = 600 },
            GlobalSearch = new RateLimitRule { PermitLimit = 3, WindowSeconds = 600 }
        }));

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.1"));
        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.2"));
        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.UserSnapshot("google:user-3"));

        Assert.Throws<RateLimitExceededException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.4")));
    }
}
