using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeAuthStateProvider(Task<AuthenticationState> stateTask) : AuthenticationStateProvider
{
    private Task<AuthenticationState> _stateTask = stateTask;

    public static FakeAuthStateProvider ForPrincipal(ClaimsPrincipal principal) =>
        new(Task.FromResult(new AuthenticationState(principal)));

    public static FakeAuthStateProvider Anonymous() =>
        ForPrincipal(new ClaimsPrincipal(new ClaimsIdentity()));

    public override Task<AuthenticationState> GetAuthenticationStateAsync() => _stateTask;

    public void SetPrincipal(ClaimsPrincipal principal)
    {
        _stateTask = Task.FromResult(new AuthenticationState(principal));
        NotifyAuthenticationStateChanged(_stateTask);
    }
}
