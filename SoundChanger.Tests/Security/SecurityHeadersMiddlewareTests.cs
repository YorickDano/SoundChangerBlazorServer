using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Integration)]
public class SecurityHeadersMiddlewareTests
{
    [Fact]
    public async Task ProductionExceptionHandler_PreservesSecurityHeaders()
    {
        var antiforgery = Substitute.For<IAntiforgery>();
        antiforgery.GetAndStoreTokens(Arg.Any<HttpContext>()).Returns(_ => throw new InvalidOperationException());
        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production;
            o.ConfigureTestServices = services => services.AddSingleton(antiforgery);
        });
        using var client = factory.CreateNoRedirectClient();
        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Something went off-key", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HomeResponse_IncludesEnforcedSecurityHeaders()
    {
        await using var factory = new SoundChangerWebAppFactory();
        using var client = factory.CreateNoRedirectClient();

        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff));
        Assert.Contains("nosniff", nosniff);

        Assert.True(response.Headers.TryGetValues("Referrer-Policy", out var referrer));
        Assert.Contains("no-referrer", referrer);

        Assert.True(response.Headers.TryGetValues("X-Frame-Options", out var frameOptions));
        Assert.Contains("DENY", frameOptions);

        Assert.True(response.Headers.TryGetValues("Permissions-Policy", out var permissions));
        Assert.Contains("camera=(), microphone=(), geolocation=()", permissions);

        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var csp));
        var cspValue = Assert.Single(csp);
        Assert.Contains("default-src 'self'", cspValue, StringComparison.Ordinal);
        Assert.Contains("https://*.ytimg.com", cspValue, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", cspValue, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self';", cspValue, StringComparison.Ordinal);
        Assert.Contains("media-src 'self';", cspValue, StringComparison.Ordinal);
        Assert.Contains("object-src 'none'", cspValue, StringComparison.Ordinal);
        Assert.Contains("style-src 'self';", cspValue, StringComparison.Ordinal);
        foreach (var forbidden in new[] { " ws:", " wss:", "blob:", "worker-src", "'unsafe-inline'" })
        {
            Assert.DoesNotContain(forbidden, cspValue, StringComparison.Ordinal);
        }

        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Opener-Policy")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
        Assert.False(response.Headers.Contains("Content-Security-Policy-Report-Only"));
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("id=\"components-reconnect-modal\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Hsts_MaxAgeIsOneYear_AndKestrelServerHeaderDisabled()
    {
        using var factory = new SoundChangerWebAppFactory();
        Assert.Equal(TimeSpan.FromDays(365), factory.Services.GetRequiredService<IOptions<HstsOptions>>().Value.MaxAge);
        Assert.False(factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.AddServerHeader);
    }

    [Fact]
    public async Task HttpsRedirect_IncludesSecurityHeaders()
    {
        await using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.Configuration["HttpsRedirection:Enabled"] = "true";
            o.Configuration["HTTPS_PORT"] = "443";
        });
        using var client = factory.CreateNoRedirectClient();
        using var response = await client.GetAsync("http://localhost/", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }
}
