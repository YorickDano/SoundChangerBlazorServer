using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

public class SessionRevalidatingAuthStateProviderTests
{
    [Fact]
    public async Task RevokedUser_ValidationFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var services = ProviderServices();
        var issuedAt = services.Clock.GetUtcNow();
        services.Clock.Advance(TimeSpan.FromSeconds(5));
        await services.Get<ISessionCutoffStore>()
            .RevokeAllAsync("google:revoked", services.Clock.GetUtcNow(), ct);

        var provider = services.Get<SessionRevalidatingAuthStateProvider>();
        var principal = TestUsers.Authenticated("google:revoked", authTime: issuedAt);
        var valid = await provider.ValidateAuthenticationStateForTestsAsync(new AuthenticationState(principal), ct);

        Assert.False(valid);
    }

    [Fact]
    public async Task Guest_AlwaysValid()
    {
        var ct = TestContext.Current.CancellationToken;
        using var services = ProviderServices();
        var provider = services.Get<SessionRevalidatingAuthStateProvider>();
        var valid = await provider.ValidateAuthenticationStateForTestsAsync(
            new AuthenticationState(TestUsers.Guest()),
            ct);

        Assert.True(valid);
    }

    private static TestServiceContainer ProviderServices() =>
        new TestServiceContainer()
            .Replace<ISessionCutoffStore>(new FakeSessionCutoffStore())
            .ConfigureServices(services => services.AddScoped<SessionRevalidatingAuthStateProvider>());
}
