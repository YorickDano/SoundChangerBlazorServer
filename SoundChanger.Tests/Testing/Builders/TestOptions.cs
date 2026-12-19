using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.Options;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Builders;

internal static class TestOptions
{
    public static GoogleOAuthOptions GoogleOAuth(Action<GoogleOAuthOptions>? configure = null)
    {
        var options = new GoogleOAuthOptions
        {
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            RedirectUri = "https://localhost:7242/oauthcallback",
            AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth",
            TokenUrl = "https://oauth2.googleapis.com/token",
            Scope = "https://www.googleapis.com/auth/youtube.readonly"
        };
        configure?.Invoke(options);
        return options;
    }

    public static AudioLimitsOptions AudioLimits(Action<AudioLimitsOptions>? configure = null)
    {
        var limits = new AudioLimitsOptions();
        configure?.Invoke(limits);
        return limits;
    }

    public static RateLimitOptions DisabledRateLimits() => new() { Enabled = false };

    public static RateLimitOptions RateLimits(Action<RateLimitOptions>? configure = null)
    {
        var options = new RateLimitOptions();
        configure?.Invoke(options);
        return options;
    }

    public static AccessOptions Access(Action<AccessOptions>? configure = null)
    {
        var options = new AccessOptions();
        configure?.Invoke(options);
        return options;
    }

    public static WorkspaceOptions Workspace(Action<WorkspaceOptions>? configure = null)
    {
        var options = new WorkspaceOptions();
        configure?.Invoke(options);
        return options;
    }
}
