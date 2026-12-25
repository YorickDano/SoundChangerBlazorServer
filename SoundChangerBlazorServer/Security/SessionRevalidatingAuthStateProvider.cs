using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChangerBlazorServer.Security;

public sealed class SessionRevalidatingAuthStateProvider(
    ILoggerFactory loggerFactory,
    ISessionCutoffStore cutoffs,
    IOptions<WorkspaceOptions> workspaceOptions,
    TimeProvider timeProvider)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(2);

    internal Task<bool> ValidateAuthenticationStateForTestsAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken = default) =>
        ValidateAuthenticationStateAsync(authenticationState, cancellationToken);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken) =>
        authenticationState.User.Identity?.IsAuthenticated != true
        || await SessionPolicy.EvaluateAsync(
            authenticationState.User,
            cutoffs,
            workspaceOptions.Value,
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false) == SessionVerdict.Valid;
}
