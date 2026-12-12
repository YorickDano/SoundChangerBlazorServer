using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class CircuitUserContextTests
{
    [Fact]
    public void Current_ReadsAlreadyCompletedAuthenticationStateWithoutBlocking()
    {
        var principal = ClaimsPrincipalBuilder.Authenticated("google:fast", "fast@example.com");
        var provider = FakeAuthStateProvider.ForPrincipal(principal);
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
        var provider = new FakeAuthStateProvider(tcs.Task);
        var context = new CircuitUserContext(provider);

        Assert.Throws<InvalidOperationException>(() => _ = context.Current);

        var initTask = context.EnsureInitializedAsync();
        var principal = ClaimsPrincipalBuilder.Authenticated("google:async", "async@example.com");
        tcs.SetResult(new AuthenticationState(principal));

        var snapshot = await initTask;
        Assert.Equal("google:async", snapshot.UserId);
        Assert.Same(snapshot, context.Current);
    }
}
