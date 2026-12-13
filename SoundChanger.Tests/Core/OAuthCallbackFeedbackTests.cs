using SoundChanger.Core.OAuth;
using SoundChanger.Tests.Testing.Attributes;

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
    }
}
