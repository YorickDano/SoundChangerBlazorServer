using NSubstitute;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class SignInNavigationTests
{
    [Fact]
    public void PendingUploadRequiresConfirmationUntilDisposed()
    {
        using var ws = new TestWorkspace();
        using (ws.UserWorkspace.OpenStaging(1024))
        {
            Assert.True(SignInNavigation.RequiresConfirmation(ws.UserWorkspace));
        }

        Assert.False(SignInNavigation.RequiresConfirmation(ws.UserWorkspace));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignInAsync_OnlyPromptsForActiveWork(bool prompt)
    {
        var workspace = Substitute.For<IUserWorkspace>();
        workspace.HasWorkInFlight.Returns(prompt);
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
