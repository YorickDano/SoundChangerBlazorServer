using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Security;

public sealed class SignInNavigation(IUserWorkspace workspace, NavigationManager navigation, IJSRuntime js)
{
    internal static bool RequiresConfirmation(IUserWorkspace workspace) =>
        workspace.JobState != AudioJobState.Idle || workspace.HasReservedPaths || workspace.HasActiveJobs;

    public async Task SignInAsync(string? returnUrl = null)
    {
        if (RequiresConfirmation(workspace)
            && !await js.TryInvokeAsync("soundChanger.confirmSignIn", CancellationToken.None, fallback: false))
        {
            return;
        }

        var query = returnUrl is null ? "" : "?returnUrl=" + Uri.EscapeDataString(returnUrl);
        navigation.NavigateTo("/auth/google/login" + query, forceLoad: true);
    }
}
