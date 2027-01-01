using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Security;

public sealed class SignInNavigation(
    IUserWorkspace workspace,
    NavigationManager navigation,
    IJSRuntime js,
    ILogger<SignInNavigation> logger)
{
    internal static bool RequiresConfirmation(IUserWorkspace workspace) =>
        workspace.HasWorkInFlight;

    public async Task SignInAsync(string? returnUrl = null)
    {
        var needsConfirmation = RequiresConfirmation(workspace)
            || await js.TryInvokeAsync(logger, "soundChanger.hasActiveUpload", CancellationToken.None, fallback: false);
        if (needsConfirmation
            && !await js.TryInvokeAsync(logger, "soundChanger.confirmSignIn", CancellationToken.None, fallback: false))
        {
            return;
        }

        var query = returnUrl is null ? "" : "?returnUrl=" + Uri.EscapeDataString(returnUrl);
        navigation.NavigateTo("/auth/google/login" + query, forceLoad: true);
    }
}
