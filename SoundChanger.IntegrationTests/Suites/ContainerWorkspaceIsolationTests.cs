using System.Net;
using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerWorkspaceIsolationTests(SoundChangerDockerFixture env)
{
    [Fact]
    public Task SeparateClients_ReceiveDistinctGuestWorkspaceCookiesAndReuseOwnCookie() =>
        env.RunWithFailureLogsAsync(async () =>
        {
            var ct = TestContext.Current.CancellationToken;
            using var clientA = env.CreateClient(handleCookies: false);
            using var clientB = env.CreateClient(handleCookies: false);

            using var firstA = await clientA.GetAsync("/", ct);
            using var firstB = await clientB.GetAsync("/", ct);

            var cookieA = HttpCookieAssertions.ExtractCookieValue(firstA, HttpCookieAssertions.WorkspaceCookieName);
            var cookieB = HttpCookieAssertions.ExtractCookieValue(firstB, HttpCookieAssertions.WorkspaceCookieName);

            Assert.False(string.IsNullOrWhiteSpace(cookieA));
            Assert.NotEqual(cookieA, cookieB);

            // Attach the __Host- Secure cookie explicitly because CookieContainer omits Secure cookies over HTTP.
            using var secondReqA = new HttpRequestMessage(HttpMethod.Get, "/");
            secondReqA.Headers.Add("Cookie", $"{HttpCookieAssertions.WorkspaceCookieName}={cookieA}");
            using var secondA = await clientA.SendAsync(secondReqA, ct);
            Assert.Equal(HttpStatusCode.OK, secondA.StatusCode);
            Assert.False(HttpCookieAssertions.HasSetCookie(secondA, HttpCookieAssertions.WorkspaceCookieName));
        }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("/media/nonexistent.mp3")]
    [InlineData("/media/nonexistent.wav")]
    [InlineData("/media/appsettings.json")]
    [InlineData("/media/..%2fappsettings.json")]
    [InlineData("/media/..%2f..%2fetc%2fpasswd")]
    public Task MediaEndpoint_RejectsMissingUnsupportedAndTraversalPathsWith404(string path) =>
        env.RunWithFailureLogsAsync(async () =>
        {
            using var client = env.CreateClient();
            var ct = TestContext.Current.CancellationToken;

            using var _ = await client.GetAsync("/", ct);
            using var response = await client.GetAsync(path, ct);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }, TestContext.Current.CancellationToken);
}
