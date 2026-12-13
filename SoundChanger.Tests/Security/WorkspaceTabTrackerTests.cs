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
        var principal = ClaimsPrincipalBuilder.Guest(guestKey);
        var userContext = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(principal));
        var ct = TestContext.Current.CancellationToken;

        using var tracker = new WorkspaceTabTracker(userContext, workspaces.Manager);

        await tracker.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(1, workspace.ActiveTabs);

        await tracker.OnCircuitClosedAsync(null!, ct);
        Assert.Equal(0, workspace.ActiveTabs);

        // Repeated close or Dispose must remain idempotent and never decrement below 0.
        tracker.Dispose();
        Assert.Equal(0, workspace.ActiveTabs);
    }
}
