using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public partial class StaticAssetsIntegrationTests(DefaultWebAppFixture fixture)
    : IClassFixture<DefaultWebAppFixture>
{
    [GeneratedRegex(@"^js/cutter\.interop\.[a-z0-9]+\.js$", RegexOptions.IgnoreCase)]
    private static partial Regex FingerprintedCutterRouteRegex();

    [Fact]
    public async Task MainCss_WithGzip_IsCompressedAndRevalidated()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/css/main.css");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("gzip", response.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
        Assert.True(response.Headers.CacheControl?.NoCache ?? false);
        Assert.NotNull(response.Headers.ETag);
        Assert.False(string.IsNullOrWhiteSpace(response.Headers.ETag.Tag));
        Assert.Contains("Accept-Encoding", response.Headers.Vary, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StaticAsset_WithMatchingIfNoneMatch_Returns304()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);

        using var first = await client.GetAsync("/js/cutter.interop.js", ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotNull(first.Headers.ETag);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/js/cutter.interop.js");
        conditional.Headers.IfNoneMatch.Add(first.Headers.ETag);

        using var second = await client.SendAsync(conditional, ct);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
    }

    [Fact]
    public async Task FingerprintedModule_IsImmutable()
    {
        var ct = TestContext.Current.CancellationToken;
        var manifestPath = Path.Combine(
            AppContext.BaseDirectory,
            "SoundChangerBlazorServer.staticwebassets.endpoints.json");
        Assert.True(File.Exists(manifestPath), $"Static asset manifest not found at '{manifestPath}'.");

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
        var route = doc.RootElement
            .GetProperty("Endpoints")
            .EnumerateArray()
            .Select(e => e.GetProperty("Route").GetString())
            .FirstOrDefault(r => r is not null && FingerprintedCutterRouteRegex().IsMatch(r));

        Assert.False(string.IsNullOrWhiteSpace(route), "Expected a fingerprinted js/cutter.interop.<hash>.js route in manifest.");

        // Unpublished builds include staticwebassets.runtime.json, so ASP.NET Core downgrades
        // fingerprinted Cache-Control to no-cache unless EnableStaticAssetsDevelopmentCaching is set
        // (published builds such as Docker omit runtime.json and emit immutable automatically).
        await using var cachingFactory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["EnableStaticAssetsDevelopmentCaching"] = "true";
        });
        using var client = cachingFactory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync($"/{route}", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("javascript", response.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var cacheControl = response.Headers.CacheControl?.ToString() ?? string.Empty;
        Assert.Contains("immutable", cacheControl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TimeSpan.FromSeconds(31536000), response.Headers.CacheControl?.MaxAge);
    }

    [Fact]
    public async Task BlazorServerScript_IsServed()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync("/_framework/blazor.server.js", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("javascript", response.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StaticAsset_FromCookielessClient_DoesNotIssueGuestCookie()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync("/css/main.css", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task StaticAsset_IncludesSecurityHeaders()
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync("/js/app.js", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }
}
