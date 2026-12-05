using SoundChanger.Core.OAuth;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class OAuthCallbackViewModelTests
{
    [Fact]
    public async Task ProcessAsync_RejectsInvalidState()
    {
        var clock = new FakeTimeProvider();
        var nav = new FakeNavigationManager(uri: "https://localhost/oauthcallback?code=abc&state=bad");
        var vm = new OAuthCallbackViewModel(
            new FakeTokenStorageService(),
            new FakeGoogleTokenService(),
            new OAuthStateService(clock),
            clock,
            nav);

        await vm.ProcessAsync();

        Assert.True(vm.IsError);
        Assert.Contains("Invalid or expired", vm.Status);
        Assert.Null(nav.LastNavigatedUri);
    }

    [Fact]
    public async Task ProcessAsync_ValidCallbackExchangesCodeStoresTokensAndRedirects()
    {
        var clock = new FakeTimeProvider();
        var stateService = new OAuthStateService(clock);
        var state = stateService.Create();
        var storage = new FakeTokenStorageService();
        var tokenService = new FakeGoogleTokenService();
        var nav = new FakeNavigationManager(
            uri: $"https://localhost/oauthcallback?code=auth-code&state={state}");

        var vm = new OAuthCallbackViewModel(storage, tokenService, stateService, clock, nav);

        await vm.ProcessAsync();

        Assert.False(vm.IsError);
        Assert.Equal("exchange-auth-code", storage.AccessToken);
        Assert.Equal("/youtubemusic", nav.LastNavigatedUri);
        Assert.True(nav.LastForceLoad);
    }
}
