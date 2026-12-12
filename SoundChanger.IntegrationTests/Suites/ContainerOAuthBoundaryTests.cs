using System.Net;
using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerOAuthBoundaryTests(SoundChangerDockerFixture env)
{
    [Fact]
    public Task GoogleLogin_EnforcesPkceAndBlocksOpenRedirectInReturnUrl() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient();
            var ct = TestContext.Current.CancellationToken;

            using var response = await client.GetAsync("/auth/google/login?returnUrl=https://evil.example/phish", ct);

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location?.ToString() ?? string.Empty;
            Assert.DoesNotContain("evil.example", location, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("code_challenge_method=S256", location, StringComparison.Ordinal);
            Assert.Contains("client_id=", location, StringComparison.Ordinal);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task YoutubeConnect_RequiresAuthenticationAndRedirectsSafelyForGuests() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient();
            using var response = await client.GetAsync("/auth/youtube/connect", TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith("/auth/google/login", response.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("/auth/denied", HttpStatusCode.Forbidden, "Access restricted")]
    [InlineData("/auth/error?reason=unconfigured", HttpStatusCode.ServiceUnavailable, "Google sign-in is not configured")]
    [InlineData("/auth/error?reason=failed", HttpStatusCode.Unauthorized, "Sign-in failed")]
    public Task AuthErrorAndDeniedEndpoints_ReturnExpectedStatusAndSafeHtml(
        string path,
        HttpStatusCode expectedStatus,
        string expectedSnippet) =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient(handleCookies: false);
            var ct = TestContext.Current.CancellationToken;

            using var response = await client.GetAsync(path, ct);

            Assert.Equal(expectedStatus, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(ct);
            Assert.Contains(expectedSnippet, body, StringComparison.OrdinalIgnoreCase);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task LogoutPost_WithoutAntiforgeryToken_ReturnsBadRequest() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient();
            var ct = TestContext.Current.CancellationToken;

            using var _ = await client.GetAsync("/", ct);
            using var response = await client.PostAsync("/auth/logout", new FormUrlEncodedContent([]), ct);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task ForgedOAuthCallback_IsRejectedBeforeCallingWireMockTokenEndpoint() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            Assert.SkipWhen(env.WireMock is null, "WIREMOCK_ADMIN_URL is not configured.");
            var ct = TestContext.Current.CancellationToken;

            Assert.True(await env.WireMock!.IsHealthyAsync(ct));
            await env.WireMock.ResetAsync(ct);
            await env.WireMock.StubJsonPostAsync(
                "/token",
                """{"access_token":"mock-access","refresh_token":"mock-refresh","expires_in":3600}""",
                cancellationToken: ct);

            using var client = env.CreateClient();
            using var callback = await client.GetAsync("/oauthcallback?code=forged-code&state=forged-state", ct);

            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.Equal("/youtubemusic?auth=failed&reason=signin", callback.Headers.Location?.ToString());

            // SUT must never hit Google:TokenUrl (WireMock /token) when auth/cookie validation fails.
            var tokenCalls = await env.WireMock.CountRequestsAsync("POST", "/token", ct);
            Assert.Equal(0, tokenCalls);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task AppContainer_ReachesConfiguredWireMockTokenEndpointOverDockerNetwork() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            Assert.SkipUnless(
                env.SupportsContainerControl && env.WireMock is not null,
                "Container-to-WireMock network verification requires Testcontainers mode.");

            var ct = TestContext.Current.CancellationToken;
            await env.WireMock!.ResetAsync(ct);
            await env.WireMock.StubJsonPostAsync(
                "/token",
                """{"access_token":"mock-access","refresh_token":"mock-refresh","expires_in":3600}""",
                cancellationToken: ct);

            // Verify the exact Google__TokenUrl configured inside soundchanger-sut resolves and routes to oauth-mock.
            var exec = await env.ExecInAppContainerAsync(
                ["sh", "-c", """curl -fsS -X POST -d "grant_type=authorization_code" "$Google__TokenUrl" """],
                ct);

            Assert.Equal(0, exec.ExitCode);
            Assert.Contains("mock-access", exec.Stdout, StringComparison.Ordinal);
            Assert.Equal(1, await env.WireMock.CountRequestsAsync("POST", "/token", ct));
        }, TestContext.Current.CancellationToken);
}
