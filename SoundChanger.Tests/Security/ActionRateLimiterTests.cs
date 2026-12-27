using System.ComponentModel.DataAnnotations;
using System.Net;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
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

        var ex = Assert.Throws<UserFacingException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, caller));
        Assert.NotNull(ex.RetryAfter);
        Assert.StartsWith("Too many requests", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureAllowed_GuestsShareTheLimitOfTheirClientIp()
    {
        using var limiter = CreateLimiter(permitLimit: 1);

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.1"));
        Assert.Throws<UserFacingException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.1")));

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.2"));
    }

    [Fact]
    public void EnsureAllowed_SignedInUsersAreLimitedPerAccountNotPerIp()
    {
        using var limiter = CreateLimiter(permitLimit: 1);

        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.UserSnapshot("google:a"));
        limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.UserSnapshot("google:b"));

        Assert.Throws<UserFacingException>(() =>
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
    public void RateLimitOptions_Validation_RejectsInvalidRulesWhenEnabled()
    {
        Assert.True(IsValid(new RateLimitOptions()));
        Assert.True(IsValid(new RateLimitOptions { Enabled = false, Search = new RateLimitRule { PermitLimit = 0, WindowSeconds = 0 } }));

        Assert.False(IsValid(new RateLimitOptions { Search = new RateLimitRule { PermitLimit = 0, WindowSeconds = 60 } }));
        Assert.False(IsValid(new RateLimitOptions { Upload = new RateLimitRule { PermitLimit = 5, WindowSeconds = 0 } }));
        Assert.False(IsValid(new RateLimitOptions { Download = null! }));
    }

    private static bool IsValid(RateLimitOptions options) =>
        Validator.TryValidateObject(options, new ValidationContext(options), [], validateAllProperties: true);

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
    public void RateLimitedException_UsesSingularSecondForOneSecond()
    {
        var ex = UserFacingException.RateLimited(TimeSpan.FromMilliseconds(500));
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
        Assert.Throws<UserFacingException>(() => limiter.EnsureAllowed(RateLimitedAction.Search, guest));

        var user = TestUsers.UserSnapshot("google:power-user", clientIp: "198.51.100.77");
        for (var i = 0; i < 4; i++)
        {
            limiter.EnsureAllowed(RateLimitedAction.Search, user);
        }

        Assert.Throws<UserFacingException>(() => limiter.EnsureAllowed(RateLimitedAction.Search, user));
    }

    [Fact]
    public void GuestFlood_DoesNotExhaustSignedInGlobalBudget()
    {
        using var limiter = new ActionRateLimiter(Options.Create(new RateLimitOptions
        {
            GlobalUpload = new RateLimitRule { PermitLimit = 4, WindowSeconds = 600 }
        }));
        void Guest(int i) => limiter.EnsureAllowed(RateLimitedAction.Upload, TestUsers.GuestSnapshot($"192.0.2.{i}"));
        Guest(1);
        Guest(2);
        Assert.Throws<UserFacingException>(() => Guest(3));
        var user = TestUsers.UserSnapshot("google:owner");
        limiter.EnsureAllowed(RateLimitedAction.Upload, user);
        limiter.EnsureAllowed(RateLimitedAction.Upload, user);
        Assert.Throws<UserFacingException>(() => limiter.EnsureAllowed(RateLimitedAction.Upload, user));
    }

    [Fact]
    public void GuestShare_AppliesOnlyToRulesThatExist()
    {
        using var limiter = new ActionRateLimiter(Options.Create(new RateLimitOptions { GlobalUpload = null! }));
        var guest = TestUsers.GuestSnapshot("192.0.2.1");
        limiter.EnsureAllowed(RateLimitedAction.Upload, guest);
        limiter.EnsureAllowed(RateLimitedAction.Upload, guest);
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

        Assert.Throws<UserFacingException>(() =>
            limiter.EnsureAllowed(RateLimitedAction.Search, TestUsers.GuestSnapshot("198.51.100.4")));
    }

    [Fact]
    public void ActionRateLimiter_RuleMissing_DoesNotLimit()
    {
        using var limiter = new ActionRateLimiter(Options.Create(new RateLimitOptions
        {
            Enabled = true,
            Process = null!
        }));

        var singleCaller = TestUsers.GuestSnapshot("198.51.100.1");
        for (var i = 0; i < 10; i++)
        {
            // Repeated requests from the same caller verify the missing per-caller rule uses GetNoLimiter,
            // while distinct callers verify the removed global Process rule does not cap across callers.
            limiter.EnsureAllowed(RateLimitedAction.Process, singleCaller);
            limiter.EnsureAllowed(RateLimitedAction.Process, TestUsers.GuestSnapshot($"198.51.100.{i + 2}"));
        }
    }
}
