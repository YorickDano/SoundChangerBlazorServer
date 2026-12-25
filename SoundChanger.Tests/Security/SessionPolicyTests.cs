using System.Security.Claims;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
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
        var principal = TestUsers.Authenticated("google:u1", authTime: null);

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            TestOptions.Workspace(),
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
        var principal = TestUsers.Authenticated("google:u1", authTime: BaseNow.AddSeconds(-1));

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            TestOptions.Workspace(),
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
        var principal = TestUsers.Authenticated("google:u1", authTime: BaseNow.AddSeconds(-1));

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            TestOptions.Workspace(),
            BaseNow,
            ct);

        Assert.Equal(SessionVerdict.Valid, verdict);
    }

    [Fact]
    public async Task BeyondMaxLifetime_ReturnsExpired()
    {
        var cutoffs = new FakeSessionCutoffStore();
        var options = TestOptions.Workspace(o => o.MaxSessionLifetimeDays = 30);
        var principal = TestUsers.Authenticated("google:u1", authTime: BaseNow.AddDays(-31));

        var verdict = await SessionPolicy.EvaluateAsync(
            principal,
            cutoffs,
            options,
            BaseNow,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionVerdict.Expired, verdict);
    }

    [Fact]
    public async Task MissingUserId_IsDistinctFromMissingAuthTime()
    {
        var principal = TestUsers.Authenticated(authTime: BaseNow);
        var identity = Assert.IsType<ClaimsIdentity>(principal.Identity);
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.NameIdentifier)!);

        var verdict = await SessionPolicy.EvaluateAsync(
            principal, new FakeSessionCutoffStore(), TestOptions.Workspace(), BaseNow,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionVerdict.MissingUserId, verdict);
    }
}
