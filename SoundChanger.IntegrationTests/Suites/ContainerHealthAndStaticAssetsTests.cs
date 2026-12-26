using System.Net;
using System.Net.Http.Headers;
using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerHealthAndStaticAssetsTests(SoundChangerDockerFixture env)
{
    [Fact]
    public Task HealthEndpoint_ReturnsOk() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient(handleCookies: false);
            await DockerTestAssertions.AssertHealthOkAsync(client, TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("/")]
    [InlineData("/cutter")]
    [InlineData("/youtubemusic")]
    public Task BlazorPages_RenderHtmlAndMintHttpOnlyGuestWorkspaceCookie(string path) =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient();
            var ct = TestContext.Current.CancellationToken;

            using var response = await client.GetAsync(path, ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            HttpCookieAssertions.AssertHttpOnlyCookie(response, HttpCookieAssertions.WorkspaceCookieName);
            Assert.False(response.Headers.Contains("Server"));
            Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Opener-Policy")));
            Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
            var policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("connect-src 'self';", policy, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-inline", policy, StringComparison.Ordinal);

            var html = await response.Content.ReadAsStringAsync(ct);
            Assert.Contains("blazor.server.js", html, StringComparison.OrdinalIgnoreCase);
        }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("/css/main.css", "text/css")]
    [InlineData("/_framework/blazor.server.js", "javascript")]
    [InlineData("/js/soundtouch-worklet.js", "javascript")]
    [InlineData("/js/audio-player.interop.js", "javascript")]
    [InlineData("/js/realtime-audio.interop.js", "javascript")]
    [InlineData("/js/cutter.interop.js", "javascript")]
    public Task StaticAssets_AreServedFromContainerWithExpectedContentTypes(string assetPath, string expectedMediaPart) =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient(handleCookies: false);
            using var response = await client.GetAsync(assetPath, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            Assert.Contains(expectedMediaPart, mediaType, StringComparison.OrdinalIgnoreCase);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task StaticAssets_InPublishedImage_AreBrotliCompressed() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient(handleCookies: false);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/css/main.css");
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));

            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("br", response.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
        }, TestContext.Current.CancellationToken);

    [Fact]
    public Task BlazorNegotiateEndpoint_RespondsWithConnectionMetadata() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient();
            var ct = TestContext.Current.CancellationToken;

            using var home = await client.GetAsync("/", ct);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);

            using var negotiate = await client.PostAsync("/_blazor/negotiate?negotiateVersion=1", content: null, ct);

            Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);
            var payload = await negotiate.Content.ReadAsStringAsync(ct);
            Assert.Contains("connectionId", payload, StringComparison.Ordinal);
        }, TestContext.Current.CancellationToken);
}
