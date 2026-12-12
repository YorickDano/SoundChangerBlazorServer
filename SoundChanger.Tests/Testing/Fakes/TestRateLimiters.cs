using Microsoft.Extensions.Options;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Testing.Fakes;

internal static class TestRateLimiters
{
    public static ActionRateLimiter Disabled() =>
        new(Options.Create(new RateLimitOptions { Enabled = false }));

    public static ActionRateLimiter WithOptions(RateLimitOptions options) =>
        new(Options.Create(options));

    public static ActionRateLimiter Configure(Action<RateLimitOptions> configure)
    {
        var options = new RateLimitOptions();
        configure(options);
        return new ActionRateLimiter(Options.Create(options));
    }
}
