using Microsoft.Extensions.DependencyInjection;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Harnesses;

/// <summary>
/// Generic fluent configuration extensions for <see cref="TestServiceContainer"/> and its
/// typed harness subclasses, avoiding repetitive <c>new</c> method hiding in each harness.
/// </summary>
internal static class TestServiceContainerExtensions
{
    public static T ConfigureServices<T>(this T container, Action<IServiceCollection> configure)
        where T : TestServiceContainer
    {
        container.ApplyConfigureServices(configure);
        return container;
    }

    public static T WithUser<T>(this T container, FakeUserContext userContext)
        where T : TestServiceContainer
    {
        container.ApplyUser(userContext);
        return container;
    }

    public static T WithRateLimit<T>(this T container, Action<RateLimitOptions> configure)
        where T : TestServiceContainer
    {
        container.ApplyRateLimit(configure);
        return container;
    }

    public static T WithGoogleOAuth<T>(this T container, Action<GoogleOAuthSettings> configure)
        where T : TestServiceContainer
    {
        container.ApplyGoogleOAuth(configure);
        return container;
    }

    public static T WithUnconfiguredGoogleOAuth<T>(this T container)
        where T : TestServiceContainer
    {
        container.ApplyUnconfiguredGoogleOAuth();
        return container;
    }
}
