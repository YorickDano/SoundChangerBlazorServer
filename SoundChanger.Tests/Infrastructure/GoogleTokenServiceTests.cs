using System.Net;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Http;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class GoogleTokenServiceTests
{
    private static GoogleOAuthSettings Settings => TestOptions.GoogleOAuth(o =>
    {
        o.ClientId = "client";
        o.ClientSecret = "secret";
        o.RedirectUri = "https://localhost/callback";
        o.TokenUrl = "https://accounts.example.com/token";
    });

    [Fact]
    public async Task ExchangeCodeAsync_PostsAuthorizationCodeGrantWithCodeVerifier()
    {
        using var handler = new StubHttpMessageHandler(_ => HttpTestResponses.Json(
            """{"access_token":"access","refresh_token":"refresh","expires_in":3600}"""));
        using var factory = new StubHttpClientFactory(handler);
        var service = new GoogleTokenService(factory, Options.Create(Settings));

        var token = await service.ExchangeCodeAsync(
            "authorization-code",
            "pkce-verifier-value",
            TestContext.Current.CancellationToken);

        Assert.Equal("access", token.AccessToken);
        Assert.Equal("refresh", token.RefreshToken);
        Assert.Equal(3600, token.ExpiresIn);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("https://accounts.example.com/token", handler.LastRequest.RequestUri!.ToString());

        var form = handler.LastRequestBody!;
        Assert.Contains("code=authorization-code", form);
        Assert.Contains("code_verifier=pkce-verifier-value", form);
        Assert.Contains("client_id=client", form);
        Assert.Contains("client_secret=secret", form);
        Assert.Contains("redirect_uri=https%3A%2F%2Flocalhost%2Fcallback", form);
        Assert.Contains("grant_type=authorization_code", form);
        Assert.DoesNotContain("refresh_token", form);
    }

    [Fact]
    public async Task RefreshTokenAsync_PostsRefreshTokenGrant()
    {
        using var handler = new StubHttpMessageHandler(_ => HttpTestResponses.Json(
            """{"access_token":"new-access","expires_in":1800}"""));
        using var factory = new StubHttpClientFactory(handler);
        var service = new GoogleTokenService(factory, Options.Create(Settings));

        var token = await service.RefreshTokenAsync("old-refresh", TestContext.Current.CancellationToken);

        Assert.Equal("new-access", token.AccessToken);
        var form = handler.LastRequestBody!;
        Assert.Contains("refresh_token=old-refresh", form);
        Assert.Contains("grant_type=refresh_token", form);
    }

    [Fact]
    public async Task RevokeAsync_PostsTokenToGoogleRevokeEndpoint()
    {
        using var handler = new StubHttpMessageHandler(_ => HttpTestResponses.Status(HttpStatusCode.OK));
        using var factory = new StubHttpClientFactory(handler);
        var service = new GoogleTokenService(factory, Options.Create(Settings));

        await service.RevokeAsync("token-to-revoke", TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(GoogleTokenService.DefaultRevokeUrl, handler.LastRequest.RequestUri!.ToString());
        Assert.Contains("token=token-to-revoke", handler.LastRequestBody!);
    }

    [Fact]
    public async Task ExchangeCodeAsync_ThrowsForUnsuccessfulResponse()
    {
        using var handler = new StubHttpMessageHandler(_ =>
            HttpTestResponses.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest));
        using var factory = new StubHttpClientFactory(handler);
        var service = new GoogleTokenService(factory, Options.Create(Settings));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExchangeCodeAsync("bad-code", "verifier", TestContext.Current.CancellationToken));

        Assert.Contains("400", exception.Message);
        Assert.Contains("invalid_grant", exception.Message);
    }

    [Fact]
    public async Task ExchangeCodeAsync_ReportsInvalidClientErrorFromGoogle()
    {
        using var handler = new StubHttpMessageHandler(_ => HttpTestResponses.Json(
            """{"error":"invalid_client","error_description":"The provided client secret is invalid."}""",
            HttpStatusCode.Unauthorized));
        using var factory = new StubHttpClientFactory(handler);
        var service = new GoogleTokenService(factory, Options.Create(Settings));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExchangeCodeAsync("code", "verifier", TestContext.Current.CancellationToken));

        Assert.Contains("401", exception.Message);
        Assert.Contains("invalid_client", exception.Message);
        Assert.Contains("The provided client secret is invalid.", exception.Message);
        Assert.Contains("Google:ClientSecret", exception.Message);
    }

    [Fact]
    public async Task ExchangeCodeAsync_ThrowsWhenAccessTokenIsMissing()
    {
        using var handler = new StubHttpMessageHandler(_ => HttpTestResponses.Json("""{"expires_in":3600}"""));
        using var factory = new StubHttpClientFactory(handler);
        var service = new GoogleTokenService(factory, Options.Create(Settings));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExchangeCodeAsync("code", "verifier", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Constructor_RejectsMissingHttpClientFactory()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new GoogleTokenService(null!, Options.Create(Settings)));
    }
}
