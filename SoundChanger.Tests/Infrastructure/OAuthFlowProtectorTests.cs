using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.OAuth;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class OAuthFlowProtectorTests
{
    [Fact]
    public void ProtectAndUnprotect_RoundTripsTicket()
    {
        var clock = TestOptions.Clock(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var protector = new OAuthFlowProtector(new EphemeralDataProtectionProvider(), clock);
        var ticket = new OAuthFlowTicket(
            "state-token",
            "pkce-verifier",
            "google:user-1",
            clock.GetUtcNow().AddMinutes(10));

        var protectedValue = protector.Protect(ticket);
        var ok = protector.TryUnprotect(protectedValue, out var roundTripped);

        Assert.True(ok);
        Assert.Equal(ticket, roundTripped);
    }

    [Fact]
    public void TryUnprotect_RejectsExpiredTicket()
    {
        var clock = TestOptions.Clock(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var protector = new OAuthFlowProtector(new EphemeralDataProtectionProvider(), clock);
        var ticket = new OAuthFlowTicket(
            "state-token",
            "pkce-verifier",
            "google:user-1",
            clock.GetUtcNow().AddMinutes(10));

        var protectedValue = protector.Protect(ticket);
        clock.Advance(TimeSpan.FromMinutes(11));

        Assert.False(protector.TryUnprotect(protectedValue, out var result));
        Assert.Null(result);
    }

    [Fact]
    public void TryUnprotect_RejectsTamperedOrWrongKeyPayload()
    {
        var clock = TestOptions.Clock();
        var protectorA = new OAuthFlowProtector(new EphemeralDataProtectionProvider(), clock);
        var protectorB = new OAuthFlowProtector(new EphemeralDataProtectionProvider(), clock);

        var protectedValue = protectorA.Protect(new OAuthFlowTicket(
            "state",
            "verifier",
            "google:u1",
            clock.GetUtcNow().AddMinutes(10)));

        Assert.False(protectorA.TryUnprotect(protectedValue + "tampered", out _));
        Assert.False(protectorB.TryUnprotect(protectedValue, out _));
    }
}
