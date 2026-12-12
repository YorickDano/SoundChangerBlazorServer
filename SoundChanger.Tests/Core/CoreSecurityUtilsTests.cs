using SoundChanger.Core.OAuth;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class CoreSecurityUtilsTests
{
    [Fact]
    public void WorkspacePathGuard_AcceptsNestedFileAndBlocksSiblingPrefixAndTraversal()
    {
        using var dir = new TestDirectory();
        var root = dir.SubDirectory("ws");
        var sibling = dir.SubDirectory("ws-other");

        Assert.True(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(sibling, "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(root, Path.Combine(root, "..", "ws-other", "track.mp3")));
        Assert.False(WorkspacePathGuard.IsWithinRoot(string.Empty, Path.Combine(root, "track.mp3")));
    }

    [Fact]
    public void ExternalUrls_EscapesYoutubeVideoId()
    {
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", ExternalUrls.YouTubeVideo("dQw4w9WgXcQ"));
        Assert.Equal("https://www.youtube.com/watch?v=a%26b%3Dc", ExternalUrls.YouTubeVideo("a&b=c"));
    }

    [Fact]
    public void OAuthCallbackFeedback_BuildsExpectedRedirectUrls()
    {
        Assert.Equal("/youtubemusic?auth=ok", OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusOk));
        Assert.Equal(
            "/youtubemusic?auth=failed&reason=state",
            OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusFailed, OAuthCallbackFeedback.ReasonState));
    }
}
