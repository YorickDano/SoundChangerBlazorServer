using System.Net;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Http;

public class RequireSignInEndpointsIntegrationTests(RequireSignInWebAppFixture fixture)
    : IClassFixture<RequireSignInWebAppFixture>
{
    [Fact]
    public async Task AnonymousYoutubeConnectGet_RedirectsLocally_AndMusicStillRequiresSignIn()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;
        using var redirect = await client.GetAsync("/auth/youtube/connect", ct);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal("/youtubemusic", redirect.Headers.Location?.OriginalString);

        using var music = await client.GetAsync("/youtubemusic", ct);
        Assert.True(music.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task HealthEndpoint_RemainsAccessibleWhenRequireSignInIsEnabled()
    {
        var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/css/main.css")]
    [InlineData("/_framework/blazor.web.js")]
    public async Task StaticAssets_AreServedAnonymouslyWhenRequireSignInIsEnabled(string path)
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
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

        var anonUpload = await anonClient.PostAsync("/media/upload", new ByteArrayContent([1, 2, 3]), ct);
        Assert.True(anonUpload.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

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

    [Fact]
    public async Task Logout_OldCookieRejectedAfterwards()
    {
        const string userId = "google:cookie-owner";
        const string email = "cookie-owner@example.com";
        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.UseTestHeaderAuth = false;
            o.Configuration["Access:RequireSignIn"] = "true";
            o.Configuration["Access:AllowedEmails:0"] = email;
            o.Configuration["Google:ClientId"] = "test-id";
            o.Configuration["Google:ClientSecret"] = "test-secret";
        });

        var ct = TestContext.Current.CancellationToken;
        var authCookie = factory.CreateAuthCookie(userId, email, DateTimeOffset.UtcNow.AddSeconds(-5));

        var client = factory.CreateNoRedirectClient(handleCookies: false);
        using var homeRequest = new HttpRequestMessage(HttpMethod.Get, "/");
        homeRequest.Headers.Add("Cookie", authCookie);
        using var homeResponse = await client.SendAsync(homeRequest, ct);
        Assert.Equal(HttpStatusCode.OK, homeResponse.StatusCode);

        var (afName, afValue) = HttpClientTestExtensions.ParseSetCookie(
            homeResponse,
            SoundChangerBlazorServer.Security.AuthConstants.GetAntiforgeryCookieName(factory.IsDevelopment) + "=");
        var afToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(
            factory,
            homeResponse,
            userId,
            email);

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/logout")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("__RequestVerificationToken", afToken)])
        };
        logoutRequest.Headers.Add("Cookie", $"{authCookie}; {afName}={afValue}");
        using var logoutResponse = await client.SendAsync(logoutRequest, ct);
        Assert.Equal(HttpStatusCode.Redirect, logoutResponse.StatusCode);

        // Replaying the stolen/copied auth cookie must now be rejected.
        using var replayRequest = new HttpRequestMessage(HttpMethod.Get, "/");
        replayRequest.Headers.Add("Cookie", authCookie);
        using var replayResponse = await client.SendAsync(replayRequest, ct);
        Assert.Equal(HttpStatusCode.Redirect, replayResponse.StatusCode);
        Assert.Contains("accounts.google.com", replayResponse.Headers.Location?.ToString() ?? string.Empty);

        // A second tab may still submit the original signed-in form after the cutoff.
        using var stale = new HttpRequestMessage(HttpMethod.Post, "/auth/logout")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("__RequestVerificationToken", afToken)])
        };
        stale.Headers.Add("Cookie", $"{authCookie}; {afName}={afValue}");
        using var response = await client.SendAsync(stale, ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
        Assert.Equal("\"cache\"", Assert.Single(response.Headers.GetValues("Clear-Site-Data")));
        var cookies = response.Headers.GetValues("Set-Cookie");
        Assert.Contains(cookies, c => c.StartsWith("__Host-sc_auth=;", StringComparison.Ordinal));
        Assert.Contains(cookies, c => c.StartsWith("__Host-sc_ws=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuthDeniedPage_Returns403()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/auth/denied", ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Access restricted", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthErrorPage_Failed_Returns401()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/auth/error?reason=failed", ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Sign-in failed", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task YoutubeConnect_Anonymous_IsChallenged()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.PostAsync("/auth/youtube/connect", new FormUrlEncodedContent([]), ct);

        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RequireSignIn_Challenge_DoesNotSetGuestCookie()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);
        var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join("; ", values)
            : string.Empty;
        Assert.DoesNotContain("sc_ws", setCookies, StringComparison.OrdinalIgnoreCase);
    }
}
