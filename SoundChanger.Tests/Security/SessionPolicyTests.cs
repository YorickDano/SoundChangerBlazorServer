using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class SessionPolicyTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MissingAuthTime_ReturnsMissingAuthTime()
    {
        var cutoffs = new FakeSessionCutoffStore();
        var principal = CreateAuthenticatedPrincipal("google:u1", authTime: null);

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            new WorkspaceOptions(),
            BaseNow,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionVerdict.MissingAuthTime, verdict);
    }

    [Fact]
    public async Task AuthTimeBeforeCutoff_ReturnsRevoked()
    {
        var ct = TestContext.Current.CancellationToken;
        var cutoffs = new FakeSessionCutoffStore();
        await cutoffs.RevokeAllAsync("google:u1", BaseNow, ct);
        var principal = CreateAuthenticatedPrincipal("google:u1", BaseNow.AddSeconds(-1));

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            new WorkspaceOptions(),
            BaseNow,
            ct);

        Assert.Equal(SessionVerdict.Revoked, verdict);
    }

    [Fact]
    public async Task AuthTimeAfterCutoff_ReturnsValid()
    {
        var ct = TestContext.Current.CancellationToken;
        var cutoffs = new FakeSessionCutoffStore();
        await cutoffs.RevokeAllAsync("google:u1", BaseNow.AddSeconds(-5), ct);
        var principal = CreateAuthenticatedPrincipal("google:u1", BaseNow.AddSeconds(-1));

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            new WorkspaceOptions(),
            BaseNow,
            ct);

        Assert.Equal(SessionVerdict.Valid, verdict);
    }

    [Fact]
    public async Task BeyondMaxLifetime_ReturnsExpired()
    {
        var cutoffs = new FakeSessionCutoffStore();
        var options = new WorkspaceOptions { MaxSessionLifetimeDays = 30 };
        var principal = CreateAuthenticatedPrincipal("google:u1", BaseNow.AddDays(-31));

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            options,
            BaseNow,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionVerdict.Expired, verdict);
    }

    private static ClaimsPrincipal CreateAuthenticatedPrincipal(string userId, DateTimeOffset? authTime)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Email, "user@example.com")
        };
        if (authTime is { } value)
        {
            claims.Add(new Claim(
                AuthConstants.AuthTimeClaim,
                value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }
}
