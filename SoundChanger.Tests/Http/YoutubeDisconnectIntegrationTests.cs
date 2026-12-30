using System.Net;
using Google.Apis.Auth.OAuth2.Flows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Hosting;
using SoundChanger.Tests.Testing.Http;

namespace SoundChanger.Tests.Http;

public class YoutubeDisconnectIntegrationTests
{
    [Fact]
    public async Task Disconnect_Anonymous_ChallengesAndDoesNotRevoke()
    {
        var revokeCalls = 0;
        await using var factory = CreateFactory(useTestHeaderAuth: false, (_, _) =>
        {
            Interlocked.Increment(ref revokeCalls);
            return Task.FromResult(HttpTestResponses.Status(HttpStatusCode.OK));
        });
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient(handleCookies: false);

        using var response = await client.PostAsync("/auth/youtube/disconnect", new FormUrlEncodedContent([]), ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("accounts.google.com", response.Headers.Location?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, revokeCalls);
    }

    [Fact]
    public async Task Disconnect_AuthenticatedWithoutAntiforgery_Returns400AndKeepsTokens()
    {
        const string userId = "google:disconnect-no-af";
        var revokeCalls = 0;
        await using var factory = CreateFactory(useTestHeaderAuth: true, (_, _) =>
        {
            Interlocked.Increment(ref revokeCalls);
            return Task.FromResult(HttpTestResponses.Status(HttpStatusCode.OK));
        });
        var ct = TestContext.Current.CancellationToken;
        var tokenStore = factory.Services.GetRequiredService<IOAuthTokenStore>();
        await tokenStore.StoreTokensAsync(userId, "access", "refresh", DateTimeOffset.UtcNow.AddHours(1), null, ct);

        using var client = factory.CreateNoRedirectClient().WithTestUser(userId, "alice@example.com");
        using var response = await client.PostAsync("/auth/youtube/disconnect", new FormUrlEncodedContent([]), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, revokeCalls);
        var remaining = await tokenStore.GetTokensAsync(userId, ct);
        Assert.NotNull(remaining);
        Assert.Equal("refresh", remaining.RefreshToken);
    }

    [Fact]
    public async Task Disconnect_AuthenticatedWithAntiforgery_RedirectsClearsTokensAndRevokesRefreshToken()
    {
        const string userId = "google:disconnect-ok";
        var revokeCalls = 0;
        string? revokedPayload = null;
        await using var factory = CreateFactory(useTestHeaderAuth: true, async (req, token) =>
        {
            Interlocked.Increment(ref revokeCalls);
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(token);
            revokedPayload = $"{req.RequestUri} {body}";
            return HttpTestResponses.Status(HttpStatusCode.OK);
        });
        var ct = TestContext.Current.CancellationToken;
        var tokenStore = factory.Services.GetRequiredService<IOAuthTokenStore>();
        await tokenStore.StoreTokensAsync(userId, "access", "refresh-secret-token", DateTimeOffset.UtcNow.AddHours(1), null, ct);

        using var client = factory.CreateNoRedirectClient().WithTestUser(userId, "alice@example.com");
        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);

        using var response = await client.PostWithAntiforgeryAsync(
            factory,
            "/auth/youtube/disconnect",
            home,
            userId,
            "alice@example.com",
            cancellationToken: ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/youtubemusic?auth=disconnected", response.Headers.Location?.ToString());
        Assert.Null(await tokenStore.GetTokensAsync(userId, ct));
        Assert.Equal(1, revokeCalls);
        Assert.Contains("refresh-secret-token", revokedPayload, StringComparison.Ordinal);
    }

    private static SoundChangerWebAppFactory CreateFactory(
        bool useTestHeaderAuth,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> onRevoke) =>
        new(o =>
        {
            o.UseTestHeaderAuth = useTestHeaderAuth;
            o.Configuration["Google:ClientId"] = "test-client-id";
            o.Configuration["Google:ClientSecret"] = "test-client-secret";
            o.ConfigureTestServices = services =>
                services.Replace(ServiceDescriptor.Singleton<IAuthorizationCodeFlow>(_ =>
                    StubGoogleAuthFlowFactory.Create(onRevoke)));
        });
}
