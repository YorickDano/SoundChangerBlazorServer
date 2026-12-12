using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

public class SecurityHeadersMiddlewareTests
{
    [Fact]
    public async Task HomeResponse_IncludesEnforcedSecurityHeaders()
    {
        using var temp = new TempDirectory();
        using var factory = CreateFactory(temp, cspReportOnly: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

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
        Assert.False(response.Headers.Contains("Content-Security-Policy-Report-Only"));
    }

    [Fact]
    public async Task ReportOnlyMode_EmitsContentSecurityPolicyReportOnlyHeader()
    {
        using var temp = new TempDirectory();
        using var factory = CreateFactory(temp, cspReportOnly: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.True(response.Headers.Contains("Content-Security-Policy-Report-Only"));
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    private static WebApplicationFactory<Program> CreateFactory(TempDirectory temp, bool cspReportOnly) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["HttpsRedirection:Enabled"] = "false",
                    ["SecurityHeaders:Enabled"] = "true",
                    ["SecurityHeaders:CspReportOnly"] = cspReportOnly ? "true" : "false",
                    ["Storage:DatabasePath"] = temp.File("test.db"),
                    ["DataProtection:KeysPath"] = temp.File("keys")
                });
            });
        });
}
