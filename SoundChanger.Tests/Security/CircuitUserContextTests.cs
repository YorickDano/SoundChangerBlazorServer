using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

public class CircuitUserContextTests
{
    [Fact]
    public void Current_ReadsAlreadyCompletedAuthenticationStateWithoutBlocking()
    {
        var principal = CreateAuthenticatedPrincipal("google:fast", "fast@example.com");
        var provider = new StubAuthStateProvider(Task.FromResult(new AuthenticationState(principal)));
        var context = new CircuitUserContext(provider);

        var snapshot = context.Current;

        Assert.True(snapshot.IsAuthenticated);
        Assert.Equal("google:fast", snapshot.UserId);
        Assert.Equal(WorkspaceKey.ForUser("google:fast"), snapshot.WorkspaceKey);
    }

    [Fact]
    public async Task Current_ThrowsInsteadOfBlockingWhenAuthTaskIsPending_ThenWorksAfterEnsureInitializedAsync()
    {
        var tcs = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new StubAuthStateProvider(tcs.Task);
        var context = new CircuitUserContext(provider);

        Assert.Throws<InvalidOperationException>(() => _ = context.Current);

        var initTask = context.EnsureInitializedAsync();
        tcs.SetResult(new AuthenticationState(CreateAuthenticatedPrincipal("google:async", "async@example.com")));

        var snapshot = await initTask;
        Assert.Equal("google:async", snapshot.UserId);
        Assert.Same(snapshot, context.Current);
    }

    private static ClaimsPrincipal CreateAuthenticatedPrincipal(string userId, string email) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Email, email)
        ], "Google"));

    private sealed class StubAuthStateProvider(Task<AuthenticationState> task) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => task;
    }
}
