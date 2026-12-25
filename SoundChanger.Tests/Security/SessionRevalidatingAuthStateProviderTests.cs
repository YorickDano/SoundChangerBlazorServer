using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class SessionRevalidatingAuthStateProviderTests
{
    [Fact]
    public async Task RevokedUser_ValidationFails()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = TestClock.Create();
        var cutoffs = new FakeSessionCutoffStore();
        var issuedAt = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(5));
        await cutoffs.RevokeAllAsync("google:revoked", clock.GetUtcNow(), ct);

        using var provider = new SessionRevalidatingAuthStateProvider(
            NullLoggerFactory.Instance,
            cutoffs,
            Options.Create(new WorkspaceOptions()),
            clock);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "google:revoked"),
            new Claim(ClaimTypes.Email, "revoked@example.com"),
            new Claim(AuthConstants.AuthTimeClaim, issuedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
        ], CookieAuthenticationDefaults.AuthenticationScheme));

        var valid = await provider.ValidateAuthenticationStateForTestsAsync(new AuthenticationState(principal), ct);

        Assert.False(valid);
    }

    [Fact]
    public async Task Guest_AlwaysValid()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = TestClock.Create();
        var cutoffs = new FakeSessionCutoffStore();

        using var provider = new SessionRevalidatingAuthStateProvider(
            NullLoggerFactory.Instance,
            cutoffs,
            Options.Create(new WorkspaceOptions()),
            clock);

        var valid = await provider.ValidateAuthenticationStateForTestsAsync(
            new AuthenticationState(TestUsers.Guest()),
            ct);

        Assert.True(valid);
    }
}
