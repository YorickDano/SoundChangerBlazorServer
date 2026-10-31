using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChangerBlazorServer.Services.OAuth;

public sealed class GoogleOAuthService : IOAuthService
{
    private readonly GoogleAuthorizationUrlBuilder _urlBuilder;
    private readonly IJSRuntime _jsRuntime;
    private readonly OAuthStateService _stateService;

    public GoogleOAuthService(IOptions<GoogleOAuthSettings> settings,
                              IJSRuntime jsRuntime,
                              OAuthStateService stateService)
    {
        _urlBuilder = new GoogleAuthorizationUrlBuilder(settings.Value);
        _jsRuntime = jsRuntime;
        _stateService = stateService;
    }

    public async Task AuthorizeAsync()
    {
        var url = _urlBuilder.Build(_stateService.Create());
        await _jsRuntime.InvokeVoidAsync("open", url, "_self");
    }
}
