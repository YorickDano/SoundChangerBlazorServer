using System.Net;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Hosting;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public class YoutubeOAuthEndpointsTests(DefaultWebAppFixture defaultFixture)
    : IClassFixture<DefaultWebAppFixture>
{
    [Fact]
    public async Task Connect_Get_RedirectsToYoutubeMusicWithoutCookie()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = defaultFixture.Factory
            .CreateNoRedirectClient()
            .WithTestUser("google:alice-get", "alice@example.com");

        var response = await client.GetAsync("/auth/youtube/connect", ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/youtubemusic", response.Headers.Location?.ToString());
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            Assert.DoesNotContain(
                setCookies,
                cookie => cookie.StartsWith(AuthConstants.YoutubeCorrelationCookieName, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Connect_PostWithoutToken_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = defaultFixture.Factory
            .CreateNoRedirectClient()
            .WithTestUser("google:alice-post", "alice@example.com");

        var response = await client.PostAsync("/auth/youtube/connect", new FormUrlEncodedContent([]), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
