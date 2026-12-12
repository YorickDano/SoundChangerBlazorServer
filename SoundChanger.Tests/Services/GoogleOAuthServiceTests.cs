using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class GoogleOAuthServiceTests
{
    [Fact]
    public async Task AuthorizeAsync_NavigatesToYoutubeConnectWithForceLoad()
    {
        using var container = new TestServiceContainer();
        var service = container.GetRequiredService<IOAuthService>();

        await service.AuthorizeAsync();

        Assert.Equal("/auth/youtube/connect", container.Navigation.LastNavigatedUri);
        Assert.True(container.Navigation.LastForceLoad);
    }
}
