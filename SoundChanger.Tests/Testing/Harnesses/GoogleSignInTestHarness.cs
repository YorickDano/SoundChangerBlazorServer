using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class GoogleSignInTestHarness : IDisposable
{
    private readonly DisposableBag _disposables = new();
    private readonly ServiceProvider _services;

    public GoogleSignInTestHarness(
        Action<AccessOptions>? configureAccess = null,
        ILoggerFactory? loggerFactory = null)
    {
        Database = Track(new TestSqliteDatabase("users.db"));
        UserStore = Database.CreateUserStore();
        WorkspaceManager = Track(new TestWorkspaceManager());

        var services = new ServiceCollection()
            .Configure<AccessOptions>(options => configureAccess?.Invoke(options))
            .AddSingleton<IUserStore>(UserStore)
            .AddSingleton<IUserWorkspaceManager>(WorkspaceManager.Instance);
        if (loggerFactory is not null)
        {
            services.AddSingleton(loggerFactory);
        }

        _services = Track(services.BuildServiceProvider());
    }

    public TestSqliteDatabase Database { get; }

    public SqliteUserStore UserStore { get; }

    public TestWorkspaceManager WorkspaceManager { get; }

    public DefaultHttpContext CreateHttpContext() => new() { RequestServices = _services };

    public OAuthCreatingTicketContext CreateTicketContext(
        HttpContext httpContext,
        ClaimsIdentity identity,
        string userJson,
        AuthenticationProperties? properties = null)
    {
        var userDoc = Track(JsonDocument.Parse(userJson));
        var tokensDoc = Track(JsonDocument.Parse("""{"access_token":"tok"}"""));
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
