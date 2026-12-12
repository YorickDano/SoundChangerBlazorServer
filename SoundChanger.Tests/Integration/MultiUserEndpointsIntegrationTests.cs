using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.WebUtilities;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public class MultiUserEndpointsIntegrationTests(DefaultWebAppFixture defaultFixture)
    : IClassFixture<DefaultWebAppFixture>
{
    [Fact]
    public async Task HealthEndpoint_ReturnsOkAnonymously()
    {
        var client = defaultFixture.Factory.CreateNoRedirectClient();
        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("ok", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MediaEndpoint_IsolatesWorkspaces_SupportsRangeRequests_AndBlocksTraversal()
    {
        var factory = defaultFixture.Factory;
        var clientA = factory.CreateNoRedirectClient();
        var clientB = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        var homeA = await clientA.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeA.StatusCode);
        var homeB = await clientB.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeB.StatusCode);

        var keyA = factory.ReadGuestWorkspaceKey(homeA);
        Assert.True(WorkspaceKey.IsGuest(keyA));

        var fileBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        await factory.SeedWorkspaceFileAsync(keyA, "secret.mp3", fileBytes, ct);

        // Client A gets 200 with private, no-store & nosniff.
        var mediaA = await clientA.GetAsync("/media/secret.mp3", ct);
        Assert.Equal(HttpStatusCode.OK, mediaA.StatusCode);
        Assert.Equal("audio/mpeg", mediaA.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", mediaA.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.True(mediaA.Headers.CacheControl?.Private ?? false);
        Assert.Equal("nosniff", mediaA.Headers.GetValues("X-Content-Type-Options").Single());

        // Client A Range request returns 206 Partial Content.
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/media/secret.mp3");
        rangeReq.Headers.Range = new RangeHeaderValue(0, 15);
        var rangeResp = await clientA.SendAsync(rangeReq, ct);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        var rangeBytes = await rangeResp.Content.ReadAsByteArrayAsync(ct);
        Assert.Equal(16, rangeBytes.Length);

        // Client B gets 404 for the exact same URL.
        var mediaB = await clientB.GetAsync("/media/secret.mp3", ct);
        Assert.Equal(HttpStatusCode.NotFound, mediaB.StatusCode);

        // Path traversal attempts return 404.
        var traversal1 = await clientB.GetAsync("/media/..%2fappsettings.json", ct);
        Assert.Equal(HttpStatusCode.NotFound, traversal1.StatusCode);
        var traversal2 = await clientB.GetAsync($"/media/..%2f{keyA}%2fsecret.mp3", ct);
        Assert.Equal(HttpStatusCode.NotFound, traversal2.StatusCode);
    }

    [Fact]
    public async Task YoutubeOAuthEndpoints_EnforceSingleUseCookieAndRejectReplay()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        var userId = $"google:alice-{Guid.NewGuid():N}";
        var client = factory.CreateNoRedirectClient().WithTestUser(userId, "alice@example.com");

        var callsBefore = factory.GoogleTokenService.ExchangeCalls;

        // Start YouTube connect flow: redirects to Google and sets sc_yt_oauth cookie.
        var connectResp = await client.GetAsync("/auth/youtube/connect", ct);
        Assert.Equal(HttpStatusCode.Redirect, connectResp.StatusCode);
        var query = QueryHelpers.ParseQuery(connectResp.Headers.Location!.Query);
        var state = query["state"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(state));
        Assert.Equal("S256", query["code_challenge_method"]);

        // First callback succeeds and deletes sc_yt_oauth cookie.
        var callback1 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback1.StatusCode);
        Assert.Equal("/youtubemusic?auth=ok", callback1.Headers.Location?.ToString());
        Assert.Equal(callsBefore + 1, factory.GoogleTokenService.ExchangeCalls);

        // Replay of the exact same callback URL fails because cookie was deleted.
        var callback2 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback2.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", callback2.Headers.Location?.ToString());
        Assert.Equal(callsBefore + 1, factory.GoogleTokenService.ExchangeCalls);
    }

    [Fact]
    public async Task RequireSignIn_WithUnconfiguredGoogle_RedirectsToAnonymousErrorPageWithoutLoop()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.UseTestHeaderAuth = false;
            options.Configuration["Access:RequireSignIn"] = "true";
            options.Configuration["Google:ClientId"] = string.Empty;
            options.Configuration["Google:ClientSecret"] = string.Empty;
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient(handleCookies: false);

        var loginResp = await client.GetAsync("/auth/google/login", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.Equal("/auth/error?reason=unconfigured", loginResp.Headers.Location?.ToString());

        var errorPage = await client.GetAsync(loginResp.Headers.Location!, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, errorPage.StatusCode);
        var body = await errorPage.Content.ReadAsStringAsync(ct);
        Assert.Contains("Google sign-in is not configured", body);
    }

    [Fact]
    public async Task AllowedNetworks_BlocksUnmatchedClientsAndAllowsForwardedProxyClientInAllowlist()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.UseTestHeaderAuth = false;
            options.Configuration["Access:AllowedNetworks:0"] = "198.51.100.0/24";
            options.Configuration["ReverseProxy:Enabled"] = "true";
            options.Configuration["ReverseProxy:KnownNetworks:0"] = "0.0.0.0/0";
            options.Configuration["ReverseProxy:KnownNetworks:1"] = "::/0";
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient(handleCookies: false);

        using var denied = await client.GetAsync("/health", ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var forwardedAllowed = new HttpRequestMessage(HttpMethod.Get, "/health");
        forwardedAllowed.Headers.Add("X-Forwarded-For", "198.51.100.42");
        using var allowedResp = await client.SendAsync(forwardedAllowed, ct);
        Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);

        using var forwardedDenied = new HttpRequestMessage(HttpMethod.Get, "/health");
        forwardedDenied.Headers.Add("X-Forwarded-For", "203.0.113.99");
        using var deniedForwardedResp = await client.SendAsync(forwardedDenied, ct);
        Assert.Equal(HttpStatusCode.Forbidden, deniedForwardedResp.StatusCode);
    }
}

[TestCategory(TestCategory.Integration)]
public class RequireSignInEndpointsIntegrationTests(RequireSignInWebAppFixture fixture)
    : IClassFixture<RequireSignInWebAppFixture>
{
    [Fact]
    public async Task HealthEndpoint_RemainsAccessibleWhenRequireSignInIsEnabled()
    {
        var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AuthEndpoints_EnforceRequireSignIn_AllowedEmails_OpenRedirect_AndLogoutAntiforgery()
    {
        var factory = fixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        var anonClient = factory.CreateNoRedirectClient(handleCookies: false);

        // RequireSignIn=true rejects anonymous GET /, /_blazor, and /media/x.mp3.
        var anonHome = await anonClient.GetAsync("/", ct);
        Assert.True(anonHome.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

        var anonMedia = await anonClient.GetAsync("/media/x.mp3", ct);
        Assert.True(anonMedia.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

        var anonBlazor = await anonClient.PostAsync("/_blazor/negotiate?negotiateVersion=1", null, ct);
        Assert.Contains(anonBlazor.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized });

        var anonBlazorGet = await anonClient.GetAsync("/_blazor", ct);
        Assert.Contains(anonBlazorGet.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized });

        // Open redirect in /auth/google/login falls back to "/".
        var loginResp = await anonClient.GetAsync("/auth/google/login?returnUrl=https://evil.example/steal", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.DoesNotContain("evil.example", loginResp.Headers.Location?.ToString() ?? string.Empty);

        // Non-allowlisted authenticated user is rejected (403 / redirect to /auth/denied).
        var deniedClient = factory.CreateNoRedirectClient(handleCookies: false)
            .WithTestUser("google:other", "intruder@example.com");
        var deniedResp = await deniedClient.GetAsync("/", ct);
        Assert.True(
            deniedResp.StatusCode == HttpStatusCode.Forbidden
            || (deniedResp.StatusCode == HttpStatusCode.Redirect
                && (deniedResp.Headers.Location?.ToString().Contains("/auth/denied", StringComparison.Ordinal) ?? false)));

        // Allowlisted authenticated user gets 200 on /.
        var allowedClient = factory.CreateNoRedirectClient()
            .WithTestUser("google:owner", RequireSignInWebAppFixture.AllowedEmail);
        var okResp = await allowedClient.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // POST /auth/logout without antiforgery token -> 400 BadRequest.
        var badLogout = await allowedClient.PostAsync("/auth/logout", new FormUrlEncodedContent([]), ct);
        Assert.Equal(HttpStatusCode.BadRequest, badLogout.StatusCode);

        // POST /auth/logout with valid antiforgery token -> 302 to "/" and deletes cookies.
        var goodLogout = await allowedClient.PostWithAntiforgeryAsync(
            factory,
            "/auth/logout",
            okResp,
            "google:owner",
            RequireSignInWebAppFixture.AllowedEmail,
            cancellationToken: ct);
        Assert.Equal(HttpStatusCode.Redirect, goodLogout.StatusCode);
        Assert.Equal("/", goodLogout.Headers.Location?.ToString());
        var logoutCookies = string.Join(";", goodLogout.Headers.GetValues("Set-Cookie"));
        Assert.Contains("sc_auth=", logoutCookies);
        Assert.Contains("sc_ws=", logoutCookies);
    }
}
