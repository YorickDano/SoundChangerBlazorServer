using NSubstitute;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class SignInNavigationTests
{
    [Theory]
    [InlineData(AudioJobState.Idle, false, false)]
    [InlineData(AudioJobState.Idle, true, true)]
    [InlineData(AudioJobState.Running, false, true)]
    [InlineData(AudioJobState.Queued, false, true)]
    public async Task SignInAsync_OnlyPromptsForActiveWork(AudioJobState state, bool reserved, bool prompt)
    {
        var workspace = Substitute.For<IUserWorkspace>();
        workspace.JobState.Returns(state);
        workspace.HasReservedPaths.Returns(reserved);
        using var services = new TestServiceContainer();
        services.Replace(workspace);
        var navigation = services.Navigation;
        var js = services.JsRuntime;
        var signIn = services.GetRequiredService<SignInNavigation>();
        await signIn.SignInAsync("/youtubemusic");
        Assert.Equal(prompt ? 1 : 0, js.Invocations.Count(i => i.Identifier == "soundChanger.confirmSignIn"));
        if (prompt)
        {
            Assert.Null(navigation.LastNavigatedUri);
            js.OnInvoke = (_, _) => true;
            await signIn.SignInAsync("/youtubemusic");
        }
        Assert.Equal("/auth/google/login?returnUrl=%2Fyoutubemusic", navigation.LastNavigatedUri);
        Assert.True(navigation.LastForceLoad);
    }
}
