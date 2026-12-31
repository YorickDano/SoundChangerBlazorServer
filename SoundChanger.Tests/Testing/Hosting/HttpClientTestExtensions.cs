using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SoundChanger.Tests.Testing.Hosting;

internal static class HttpClientTestExtensions
{
    public static void AssertLocalSignOut(this HttpResponseMessage response)
    {
        Assert.Equal("\"cache\"", Assert.Single(response.Headers.GetValues("Clear-Site-Data")));
        var cookies = response.Headers.GetValues("Set-Cookie");
        Assert.Contains(cookies, c => c.StartsWith("__Host-sc_auth=;", StringComparison.Ordinal));
        Assert.Contains(cookies, c => c.StartsWith("__Host-sc_ws=;", StringComparison.Ordinal));
    }

    public static HttpClient WithTestUser(this HttpClient client, string userId, string email)
    {
        client.DefaultRequestHeaders.Remove(TestHeaderAuthHandler.UserIdHeader);
        client.DefaultRequestHeaders.Remove(TestHeaderAuthHandler.EmailHeader);
        client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.UserIdHeader, userId);
        client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.EmailHeader, email);
        return client;
    }

    public static string GenerateAntiforgeryRequestToken(
        SoundChangerWebAppFactory factory,
        HttpResponseMessage tokenSourceResponse,
        string? userId = null,
        string? email = null)
    {
        var antiforgery = factory.Services.GetRequiredService<IAntiforgery>();
        var cookiePrefix = factory.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.Name + "=";
        var (afCookieName, afCookieValue) = ParseSetCookie(tokenSourceResponse, cookiePrefix);

        var claims = new List<Claim>();
        if (!string.IsNullOrWhiteSpace(userId))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            claims.Add(new Claim(ClaimTypes.Email, email));
        }

        var afHttpContext = new DefaultHttpContext
        {
            RequestServices = factory.Services,
            User = claims.Count > 0
                ? new ClaimsPrincipal(new ClaimsIdentity(claims, TestHeaderAuthHandler.SchemeName))
                : new ClaimsPrincipal()
        };
        afHttpContext.Request.Scheme = tokenSourceResponse.RequestMessage!.RequestUri!.Scheme;
        afHttpContext.Request.Headers.Cookie = $"{afCookieName}={afCookieValue}";

        return antiforgery.GetTokens(afHttpContext).RequestToken
            ?? throw new InvalidOperationException("Failed to generate antiforgery request token.");
    }

    public static Task<HttpResponseMessage> PostWithAntiforgeryAsync(
        this HttpClient client,
        SoundChangerWebAppFactory factory,
        string requestUri,
        HttpResponseMessage tokenSourceResponse,
        string userId,
        string email,
        IEnumerable<KeyValuePair<string, string>>? extraFields = null,
        CancellationToken cancellationToken = default)
    {
        var requestToken = GenerateAntiforgeryRequestToken(factory, tokenSourceResponse, userId, email);

        var fields = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", requestToken)
        };
        if (extraFields is not null)
        {
            fields.AddRange(extraFields);
        }

        return client.PostAsync(requestUri, new FormUrlEncodedContent(fields), cancellationToken);
    }

    internal static (string Name, string Value) ParseSetCookie(HttpResponseMessage response, string namePrefix)
    {
        var setCookie = response.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith(namePrefix, StringComparison.Ordinal));
        var pair = setCookie.Split(';')[0];
        var eqIdx = pair.IndexOf('=');
        return (pair[..eqIdx], Uri.UnescapeDataString(pair[(eqIdx + 1)..]));
    }
}
