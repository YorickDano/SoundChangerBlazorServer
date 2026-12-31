using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using SoundChanger.Tests.Testing.Hosting;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Http;

public partial class BlazorHostingIntegrationTests(
    DefaultWebAppFixture defaultFixture,
    RequireSignInWebAppFixture requireSignInFixture)
    : IClassFixture<DefaultWebAppFixture>, IClassFixture<RequireSignInWebAppFixture>
{
    [GeneratedRegex(@"_framework/blazor\.web(\.[a-z0-9]+)?\.js", RegexOptions.IgnoreCase)]
    private static partial Regex BlazorWebScriptRegex();

    [Fact]
    public async Task UnknownPath_Returns404HtmlPage()
    {
        using var client = defaultFixture.Factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/no-such-page", ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("nothing at this address", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownPath_WhenRequireSignIn_RedirectsAnonymous()
    {
        using var client = requireSignInFixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/no-such-page", ct);

        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task MissingMedia_Returns404WithoutHtml()
    {
        using var client = defaultFixture.Factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);

        using var response = await client.GetAsync("/media/nonexistent-track.wav", ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task AuthDenied_Returns403_ForAnonymous_WhenRequireSignIn()
    {
        using var client = requireSignInFixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/auth/denied", ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Access restricted", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthError_WithoutReason_Returns401()
    {
        using var client = defaultFixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/auth/error", ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Sign-in failed", html, StringComparison.Ordinal);
        Assert.Contains("/auth/google/login", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ErrorPage_InProduction_ShowsRequestId_WithoutDevelopmentBlock_NoStore()
    {
        Assert.False(defaultFixture.Factory.IsDevelopment);
        using var client = defaultFixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/Error", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore ?? false);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Request ID:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Development Mode", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ASPNETCORE_ENVIRONMENT", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PostException_ReExecutesErrorPage_WithRequestId_AndNoStore()
    {
        var antiforgery = Substitute.For<IAntiforgery>();
        antiforgery.ValidateRequestAsync(Arg.Any<HttpContext>())
            .Returns(_ => Task.FromException(new InvalidOperationException("post-boom")));

        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.EnvironmentName = Environments.Production;
            o.ConfigureTestServices = services => services.AddSingleton(antiforgery);
        });
        using var client = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.PostAsync("/auth/logout", new FormUrlEncodedContent([]), ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore ?? false);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("Something went off-key", html, StringComparison.Ordinal);
        Assert.Contains("Request ID:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("post-boom", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusPages_DoNotLoadBlazorScript_InteractivePagesDo()
    {
        using var client = defaultFixture.Factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        foreach (var statusPath in new[] { "/auth/denied", "/auth/error", "/Error", "/no-such-page" })
        {
            using var response = await client.GetAsync(statusPath, ct);
            var html = await response.Content.ReadAsStringAsync(ct);
            Assert.DoesNotMatch(BlazorWebScriptRegex(), html);
        }

        foreach (var interactivePath in new[] { "/", "/cutter" })
        {
            using var response = await client.GetAsync(interactivePath, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(ct);
            Assert.Matches(BlazorWebScriptRegex(), html);
        }
    }

    [Fact]
    public async Task HomePage_SetsAntiforgeryCookie()
    {
        using var client = defaultFixture.Factory.CreateNoRedirectClient(handleCookies: false);
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("/", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookiePrefix = AuthConstants.GetAntiforgeryCookieName(defaultFixture.Factory.IsDevelopment) + "=";
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        Assert.Contains(setCookies, c => c.StartsWith(cookiePrefix, StringComparison.Ordinal));
    }
}
