namespace SoundChanger.Tests.Testing.Hosting;

/// <summary>
/// Shared default in-process host for open multi-user mode with test header auth and configured Google OAuth.
/// Reused across tests in a class to avoid repeated host startups.
/// </summary>
public sealed class DefaultWebAppFixture : IAsyncLifetime
{
    internal SoundChangerWebAppFactory Factory { get; private set; } = null!;

    public ValueTask InitializeAsync()
    {
        Factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["Google:ClientId"] = "test-client-id";
            options.Configuration["Google:ClientSecret"] = "test-client-secret";
            options.Configuration["Google:RedirectUri"] = "https://localhost:7242/oauthcallback";
            options.Configuration["Google:AuthUrl"] = "https://accounts.google.com/o/oauth2/v2/auth";
            options.Configuration["Google:TokenUrl"] = "https://oauth2.googleapis.com/token";
            options.Configuration["Google:Scope"] = "https://www.googleapis.com/auth/youtube.readonly";
        });
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => Factory.DisposeAsync();
}

/// <summary>
/// Shared in-process host with <c>Access:RequireSignIn = true</c> and an email allowlist.
/// </summary>
public sealed class RequireSignInWebAppFixture : IAsyncLifetime
{
    public const string AllowedEmail = "owner@example.com";

    internal SoundChangerWebAppFactory Factory { get; private set; } = null!;

    public ValueTask InitializeAsync()
    {
        Factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["Access:RequireSignIn"] = "true";
            options.Configuration["Access:AllowedEmails:0"] = AllowedEmail;
            options.Configuration["Google:ClientId"] = "test-client-id";
            options.Configuration["Google:ClientSecret"] = "test-client-secret";
        });
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => Factory.DisposeAsync();
}
