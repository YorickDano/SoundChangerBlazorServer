using System.Net;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Integration;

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
}
