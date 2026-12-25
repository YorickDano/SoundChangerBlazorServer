using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class OAuthCallbackFeedbackTests
{
    [Fact]
    public void BuildRedirect_BuildsExpectedRedirectUrls()
    {
        Assert.Equal("/youtubemusic?auth=ok", OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusOk));
        Assert.Equal(
            "/youtubemusic?auth=failed&reason=state",
            OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusFailed, OAuthCallbackFeedback.ReasonState));
        Assert.Equal(
            "/youtubemusic?auth=failed&reason=scope",
            OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusFailed, OAuthCallbackFeedback.ReasonScope));
        Assert.Equal(
            "/youtubemusic?auth=failed&reason=account",
            OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusFailed, OAuthCallbackFeedback.ReasonAccount));
    }
}
