using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Integration)]
public class SecurityHeadersMiddlewareTests
{
    [Fact]
    public async Task HomeResponse_IncludesEnforcedSecurityHeaders()
    {
        await using var factory = CreateFactory(cspReportOnly: false);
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
        Assert.False(response.Headers.Contains("Content-Security-Policy-Report-Only"));
    }

    [Fact]
    public async Task ReportOnlyMode_EmitsContentSecurityPolicyReportOnlyHeader()
    {
        await using var factory = CreateFactory(cspReportOnly: true);
        using var client = factory.CreateNoRedirectClient();

        using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.True(response.Headers.Contains("Content-Security-Policy-Report-Only"));
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    private static SoundChangerWebAppFactory CreateFactory(bool cspReportOnly) =>
        new(options =>
        {
            options.Configuration["SecurityHeaders:Enabled"] = "true";
            options.Configuration["SecurityHeaders:CspReportOnly"] = cspReportOnly ? "true" : "false";
        });
}
