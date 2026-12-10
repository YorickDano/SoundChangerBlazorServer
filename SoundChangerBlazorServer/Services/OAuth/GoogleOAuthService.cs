using Microsoft.AspNetCore.Components;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChangerBlazorServer.Services.OAuth;

public sealed class GoogleOAuthService : IOAuthService
{
    private readonly NavigationManager _navigationManager;

    public GoogleOAuthService(NavigationManager navigationManager)
    {
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
    }

    public Task AuthorizeAsync()
    {
        _navigationManager.NavigateTo("/auth/youtube/connect", forceLoad: true);
        return Task.CompletedTask;
    }
}
