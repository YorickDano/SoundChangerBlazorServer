using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class WorkspaceCircuitHandlerTests
{
    [Fact]
    public async Task OpenCloseAndDispose_LeasesCircuitAndReleasesExactlyOnce()
    {
        using var workspaces = new TestWorkspaceManager();
        var workspace = workspaces.CreateGuestWorkspace(out var guestKey);
        var principal = ClaimsPrincipalBuilder.Guest(guestKey);
        var userContext = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(principal));
        var ct = TestContext.Current.CancellationToken;

        using var handler = new WorkspaceCircuitHandler(userContext, workspaces.Manager);

        await handler.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(1, workspace.ActiveCircuits);

        await handler.OnCircuitClosedAsync(null!, ct);
        Assert.Equal(0, workspace.ActiveCircuits);

        // Repeated close or Dispose must remain idempotent and never decrement below 0.
        handler.Dispose();
        Assert.Equal(0, workspace.ActiveCircuits);
    }
}
