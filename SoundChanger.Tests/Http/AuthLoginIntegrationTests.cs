using System.Net;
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
