using Microsoft.Extensions.Options;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.TestHelpers;

internal static class TestRateLimiters
{
    public static ActionRateLimiter Disabled() =>
        new(Options.Create(new RateLimitOptions { Enabled = false }));

    public static ActionRateLimiter WithOptions(RateLimitOptions options) =>
        new(Options.Create(options));
}
