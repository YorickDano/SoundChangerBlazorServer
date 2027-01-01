using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Hosting;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Http;

public class AuthLoginIntegrationTests
{
    [Fact]
    public async Task GoogleLogin_CapturesCurrentGuestWorkspaceKeyInProtectedState()
    {
        await using var factory = CreateGoogleFactory();
        using var client = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var guestKey = factory.ReadGuestWorkspaceKey(home);

        using var login = await client.GetAsync("/auth/google/login?returnUrl=/cutter", ct);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var state = QueryHelpers.ParseQuery(login.Headers.Location!.Query)["state"].ToString();
        var props = UnprotectGoogleState(factory, state);

        Assert.Equal(guestKey, props.Items[GoogleAuthEvents.GuestWorkspaceItemKey]);
        Assert.Equal("/cutter", props.RedirectUri);
    }

    [Fact]
    public async Task GoogleLogin_WithoutGuestCookie_DoesNotCapturePreExistingWorkspace()
    {
        await using var factory = CreateGoogleFactory();
        using var client = factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var login = await client.GetAsync("/auth/google/login?returnUrl=/cutter", ct);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var state = QueryHelpers.ParseQuery(login.Headers.Location!.Query)["state"].ToString();
        var props = UnprotectGoogleState(factory, state);

        Assert.Equal("/cutter", props.RedirectUri);
        // WorkspaceIdentityMiddleware mints a fresh unallocated guest key on unauthenticated requests;
        // verify it matches the newly minted cookie and does not point to any pre-existing workspace.
        Assert.True(props.Items.TryGetValue(GoogleAuthEvents.GuestWorkspaceItemKey, out var captured));
        Assert.Equal(factory.ReadGuestWorkspaceKey(login), captured);
        Assert.False(factory.Services.GetRequiredService<IUserWorkspaceManager>().TryGet(captured!, out _));
    }

    [Fact]
    public async Task GoogleLogin_RevokedGuestKey_DoesNotCaptureRevokedKey()
    {
        await using var factory = CreateGoogleFactory();
        using var client = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var guestKey = factory.ReadGuestWorkspaceKey(home);

        var workspaces = factory.Services.GetRequiredService<IUserWorkspaceManager>();
        _ = workspaces.GetOrCreate(guestKey);
        await workspaces.MoveGuestWorkspaceToUserAsync(guestKey, WorkspaceKey.ForUser("google:adopted"), ct);
        Assert.True(workspaces.IsGuestKeyRevoked(guestKey));

        using var login = await client.GetAsync("/auth/google/login?returnUrl=/cutter", ct);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var state = QueryHelpers.ParseQuery(login.Headers.Location!.Query)["state"].ToString();
        var props = UnprotectGoogleState(factory, state);

        props.Items.TryGetValue(GoogleAuthEvents.GuestWorkspaceItemKey, out var captured);
        Assert.NotEqual(guestKey, captured);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoogleLogin_WithoutIdentityMiddleware_RejectsRevokedGuestInClaimsOrCookie(bool viaClaims)
    {
        await using var factory = CreateGoogleFactory();
        using var client = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;
        using var home = await client.GetAsync("/", ct);
        var key = factory.ReadGuestWorkspaceKey(home);
        var cookieName = AuthConstants.GetGuestWorkspaceCookieName(factory.IsDevelopment);
        var (_, value) = HttpClientTestExtensions.ParseSetCookie(home, cookieName + "=");
        var endpoint = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == "/auth/google/login");

        async Task<string?> CaptureGuestAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = ct };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/auth/google/login";
            context.Request.Method = HttpMethods.Get;
            if (viaClaims)
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthConstants.WorkspaceKeyClaim, key)]));
            }
            else
            {
                context.Request.Headers.Cookie = $"{cookieName}={value}";
            }

            // Invoke the mapped endpoint directly so WorkspaceIdentityMiddleware cannot replace the key.
            await endpoint.RequestDelegate!(context);
            Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
            var location = Assert.Single(context.Response.Headers.Location);
            Assert.False(string.IsNullOrWhiteSpace(location));
            Assert.True(Uri.TryCreate(new Uri(context.Request.GetEncodedUrl()), location, out var redirect));
            var state = QueryHelpers.ParseQuery(redirect.Query)["state"].ToString();
            Assert.False(string.IsNullOrWhiteSpace(state));
            var properties = UnprotectGoogleState(factory, state);
            return properties.Items.TryGetValue(GoogleAuthEvents.GuestWorkspaceItemKey, out var captured) ? captured : null;
        }

        Assert.Equal(key, await CaptureGuestAsync());
        var workspaces = factory.Services.GetRequiredService<IUserWorkspaceManager>();
        _ = workspaces.GetOrCreate(key);
        await workspaces.MoveGuestWorkspaceToUserAsync(key, WorkspaceKey.ForUser("google:adopted"), ct);
        Assert.True(workspaces.IsGuestKeyRevoked(key));
        Assert.Null(await CaptureGuestAsync());
    }

    private static SoundChangerWebAppFactory CreateGoogleFactory() =>
        new(o =>
        {
            o.UseTestHeaderAuth = false;
            o.Configuration["Google:ClientId"] = "test-client-id";
            o.Configuration["Google:ClientSecret"] = "test-client-secret";
        });

    private static Microsoft.AspNetCore.Authentication.AuthenticationProperties UnprotectGoogleState(
        SoundChangerWebAppFactory factory,
        string state)
    {
        var props = factory.Services
            .GetRequiredService<IOptionsMonitor<GoogleOptions>>()
            .Get(GoogleDefaults.AuthenticationScheme)
            .StateDataFormat.Unprotect(state);
        Assert.NotNull(props);
        return props;
    }
}
