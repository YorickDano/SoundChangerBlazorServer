using System.Security.Claims;
using System.Text.Json;
using Google.Apis.Auth.OAuth2.Flows;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class GoogleSignInTestHarness : IDisposable
{
    private readonly DisposableBag _disposables = new();
    private readonly ServiceProvider _services;

    public GoogleSignInTestHarness(
        Action<AccessOptions>? configureAccess = null,
        ILoggerFactory? loggerFactory = null,
        IUserWorkspaceManager? workspaceManager = null,
        FakeTimeProvider? clock = null,
        IOAuthTokenStore? tokenStore = null,
        IAuthorizationCodeFlow? oauthFlow = null,
        IAuthenticationService? authService = null,
        ISessionCutoffStore? sessionCutoffStore = null,
        Action<WorkspaceOptions>? configureWorkspace = null)
    {
        WorkspaceManager = Track(new TestWorkspaceManager(clock));
        SessionCutoffStore = sessionCutoffStore ?? new FakeSessionCutoffStore();

        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Development);

        var services = new ServiceCollection()
            .AddLogging()
            .Configure<AccessOptions>(options => configureAccess?.Invoke(options))
            .Configure<WorkspaceOptions>(options => configureWorkspace?.Invoke(options))
            .AddSingleton(env)
            .AddSingleton<TimeProvider>(clock ?? TimeProvider.System)
            .AddSingleton(SessionCutoffStore)
            .AddSingleton<IUserWorkspaceManager>(workspaceManager ?? WorkspaceManager.Instance)
            .AddSingleton<IOAuthTokenStore>(tokenStore ?? Track(new TestSqliteDatabase("google-signin.db")).CreateOAuthTokenStore(clock: clock))
            .AddScoped<GoogleAuthEvents>()
            .AddScoped<AuthCookieEvents>()
            .AddScoped<YoutubeConsentEvents>();

        if (loggerFactory is not null)
        {
            services.AddSingleton(loggerFactory);
        }
        else
        {
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        }

        if (oauthFlow is not null)
        {
            services.AddSingleton(oauthFlow);
        }

        if (authService is not null)
        {
            services.AddSingleton(authService);
        }

        _services = Track(services.BuildServiceProvider());
    }

    public GoogleAuthEvents GoogleAuthEvents => _services.GetRequiredService<GoogleAuthEvents>();

    public AuthCookieEvents AuthCookieEvents => _services.GetRequiredService<AuthCookieEvents>();

    public YoutubeConsentEvents YoutubeConsentEvents => _services.GetRequiredService<YoutubeConsentEvents>();

    public TestWorkspaceManager WorkspaceManager { get; }

    public ISessionCutoffStore SessionCutoffStore { get; }

    public DefaultHttpContext CreateHttpContext() => new() { RequestServices = _services };

    public OAuthCreatingTicketContext CreateTicketContext(
        HttpContext httpContext,
        ClaimsIdentity identity,
        string userJson,
        AuthenticationProperties? properties = null,
        string tokenJson = """{"access_token":"tok"}""")
    {
        var userDoc = Track(JsonDocument.Parse(userJson));
        var tokensDoc = Track(JsonDocument.Parse(tokenJson));
        var httpClient = Track(new HttpClient());
        var scheme = new AuthenticationScheme("Google", "Google", typeof(OAuthHandler<OAuthOptions>));

        return new OAuthCreatingTicketContext(
            new ClaimsPrincipal(identity),
            properties ?? new AuthenticationProperties(),
            httpContext,
            scheme,
            new OAuthOptions(),
            httpClient,
            OAuthTokenResponse.Success(tokensDoc),
            userDoc.RootElement);
    }

    public RemoteFailureContext CreateRemoteFailureContext(HttpContext httpContext, string errorMessage = "OAuth error")
    {
        var scheme = new AuthenticationScheme("Google", "Google", typeof(OAuthHandler<OAuthOptions>));
        return new RemoteFailureContext(
            httpContext,
            scheme,
            new OAuthOptions(),
            new InvalidOperationException(errorMessage));
    }

    public void Dispose() => _disposables.Dispose();

    private T Track<T>(T disposable) where T : IDisposable => _disposables.Track(disposable);
}
