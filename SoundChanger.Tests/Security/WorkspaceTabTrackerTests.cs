using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class WorkspaceTabTrackerTests
{
    [Fact]
    public async Task OpenCloseAndDispose_TracksActiveTabAndReleasesExactlyOnce()
    {
        using var workspaces = new TestWorkspaceManager();
        var workspace = workspaces.CreateGuestWorkspace(out var guestKey);
        var principal = TestUsers.Guest(guestKey);
        using var userContext = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(principal));
        var ct = TestContext.Current.CancellationToken;

        using var tracker = new WorkspaceTabTracker(userContext, workspaces.Instance);

        await tracker.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(1, workspace.ActiveTabs);

        await tracker.OnCircuitClosedAsync(null!, ct);
        Assert.Equal(0, workspace.ActiveTabs);

        // Repeated close or Dispose must remain idempotent and never decrement below 0.
        tracker.Dispose();
        Assert.Equal(0, workspace.ActiveTabs);
    }

    [Fact]
    public async Task ClosedBeforeOpenCompletes_DoesNotLeakActiveTabCount()
    {
        using var workspaces = new TestWorkspaceManager();
        var workspace = workspaces.CreateGuestWorkspace(out var guestKey);
        var principal = TestUsers.Guest(guestKey);
        var gate = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var userContext = new CircuitUserContext(new DeferredAuthStateProvider(gate.Task));
        var ct = TestContext.Current.CancellationToken;

        using var tracker = new WorkspaceTabTracker(userContext, workspaces.Instance);

        var openTask = tracker.OnCircuitOpenedAsync(null!, ct);
        await tracker.OnCircuitClosedAsync(null!, ct);
        gate.SetResult(new AuthenticationState(principal));

        await openTask;

        Assert.Equal(0, workspace.ActiveTabs);
    }

    private sealed class DeferredAuthStateProvider(Task<AuthenticationState> task) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => task;
    }
}
