using System.Net;
using Microsoft.Extensions.Options;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Http;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class GoogleOAuthClientTests
{
    private static GoogleOAuthOptions Settings => TestOptions.GoogleOAuth(o =>
    {
        o.ClientId = "client";
        o.ClientSecret = "secret";
        o.RedirectUri = "https://localhost/callback";
        o.TokenUrl = "https://accounts.example.com/token";
    });

    [Fact]
    public async Task ExchangeCodeAsync_PostsAuthorizationCodeGrantWithCodeVerifier()
    {
        using var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Json(
            """{"access_token":"access","refresh_token":"refresh","expires_in":3600}"""));
        using var factory = new FakeHttpClientFactory(handler);
        var client = new GoogleOAuthClient(factory, Options.Create(Settings));

        var token = await client.ExchangeCodeAsync(
            "authorization-code",
            "pkce-verifier-value",
            TestContext.Current.CancellationToken);

        Assert.Equal("access", token.AccessToken);
        Assert.Equal("refresh", token.RefreshToken);
        Assert.Equal(3600, token.ExpiresInSeconds);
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
        using var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Json(
            """{"access_token":"new-access","expires_in":1800}"""));
        using var factory = new FakeHttpClientFactory(handler);
        var client = new GoogleOAuthClient(factory, Options.Create(Settings));

        var token = await client.RefreshTokenAsync("old-refresh", TestContext.Current.CancellationToken);

        Assert.Equal("new-access", token.AccessToken);
        var form = handler.LastRequestBody!;
        Assert.Contains("refresh_token=old-refresh", form);
        Assert.Contains("grant_type=refresh_token", form);
    }

    [Fact]
    public async Task RevokeAsync_PostsTokenToGoogleRevokeEndpoint()
    {
        using var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Status(HttpStatusCode.OK));
        using var factory = new FakeHttpClientFactory(handler);
        var client = new GoogleOAuthClient(factory, Options.Create(Settings));

        await client.RevokeAsync("token-to-revoke", TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(GoogleOAuthClient.DefaultRevokeUrl, handler.LastRequest.RequestUri!.ToString());
        Assert.Contains("token=token-to-revoke", handler.LastRequestBody!);
    }

    [Fact]
    public async Task ExchangeCodeAsync_ThrowsGoogleOAuthExceptionForUnsuccessfulResponse()
    {
        using var handler = new FakeHttpMessageHandler(_ =>
            HttpTestResponses.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest));
        using var factory = new FakeHttpClientFactory(handler);
        var client = new GoogleOAuthClient(factory, Options.Create(Settings));

        var exception = await Assert.ThrowsAsync<GoogleOAuthException>(
            () => client.ExchangeCodeAsync("bad-code", "verifier", TestContext.Current.CancellationToken));

        Assert.Equal("invalid_grant", exception.OAuthError);
        Assert.True(exception.IsInvalidGrant);
        Assert.Contains("400", exception.Message);
        Assert.Contains("invalid_grant", exception.Message);
    }

    [Fact]
    public async Task ExchangeCodeAsync_ReportsInvalidClientErrorFromGoogle()
    {
        using var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Json(
            """{"error":"invalid_client","error_description":"The provided client secret is invalid."}""",
            HttpStatusCode.Unauthorized));
        using var factory = new FakeHttpClientFactory(handler);
        var client = new GoogleOAuthClient(factory, Options.Create(Settings));

        var exception = await Assert.ThrowsAsync<GoogleOAuthException>(
            () => client.ExchangeCodeAsync("code", "verifier", TestContext.Current.CancellationToken));

        Assert.Equal("invalid_client", exception.OAuthError);
        Assert.Contains("401", exception.Message);
        Assert.Contains("The provided client secret is invalid.", exception.Message);
        Assert.Contains("Google:ClientSecret", exception.Message);
    }

    [Fact]
    public async Task ExchangeCodeAsync_ThrowsWhenAccessTokenIsMissing()
    {
        using var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Json("""{"expires_in":3600}"""));
        using var factory = new FakeHttpClientFactory(handler);
        var client = new GoogleOAuthClient(factory, Options.Create(Settings));

        await Assert.ThrowsAsync<GoogleOAuthException>(
            () => client.ExchangeCodeAsync("code", "verifier", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Constructor_RejectsMissingHttpClientFactory()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new GoogleOAuthClient(null!, Options.Create(Settings)));
    }
}
