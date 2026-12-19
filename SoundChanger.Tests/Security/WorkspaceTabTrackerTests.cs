using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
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
        var workspace = (UserWorkspace)workspaces.CreateGuestWorkspace(out var guestKey);
        var principal = TestUsers.Guest(guestKey);
        var userContext = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(principal));
        var ct = TestContext.Current.CancellationToken;

        using var tracker = new WorkspaceTabTracker(userContext, workspaces.Instance, new GuestCircuitLimiter(new AudioLimitsOptions()));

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
        var workspace = (UserWorkspace)workspaces.CreateGuestWorkspace(out var guestKey);
        var principal = TestUsers.Guest(guestKey);
        var gate = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userContext = new CircuitUserContext(new DeferredAuthStateProvider(gate.Task));
        var ct = TestContext.Current.CancellationToken;

        using var tracker = new WorkspaceTabTracker(userContext, workspaces.Instance, new GuestCircuitLimiter(new AudioLimitsOptions()));

        var openTask = tracker.OnCircuitOpenedAsync(null!, ct);
        await tracker.OnCircuitClosedAsync(null!, ct);
        gate.SetResult(new AuthenticationState(principal));

        await openTask;

        Assert.Equal(0, workspace.ActiveTabs);
    }

    [Fact]
    public async Task GuestCircuitLimiter_RejectsExcessGuestCircuitsPerIpAndReleasesOnClose()
    {
        var limits = TestOptions.AudioLimits(o => o.MaxGuestCircuitsPerIp = 2);
        using var workspaces = new TestWorkspaceManager(limits: limits);
        var limiter = new GuestCircuitLimiter(limits);
        var ct = TestContext.Current.CancellationToken;

        var guestKey = WorkspaceKey.CreateGuest();
        var guestPrincipal = TestUsers.Guest(guestKey, clientIp: "203.0.113.10");

        var ctx1 = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(guestPrincipal));
        var ctx2 = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(guestPrincipal));
        var ctx3 = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(guestPrincipal));
        using var tracker1 = new WorkspaceTabTracker(ctx1, workspaces.Instance, limiter);
        using var tracker2 = new WorkspaceTabTracker(ctx2, workspaces.Instance, limiter);
        using var tracker3 = new WorkspaceTabTracker(ctx3, workspaces.Instance, limiter);

        await tracker1.OnCircuitOpenedAsync(null!, ct);
        await tracker2.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(2, limiter.GetActiveCount("203.0.113.10"));

        await Assert.ThrowsAsync<SoundChanger.Core.Services.UserFacingException>(() =>
            tracker3.OnCircuitOpenedAsync(null!, ct));
        Assert.Equal(2, limiter.GetActiveCount("203.0.113.10"));

        // Closing one circuit frees a slot for the next guest circuit.
        await tracker1.OnCircuitClosedAsync(null!, ct);
        Assert.Equal(1, limiter.GetActiveCount("203.0.113.10"));
        await tracker3.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(2, limiter.GetActiveCount("203.0.113.10"));

        // Signed-in users are never blocked by the guest circuit cap.
        var userPrincipal = TestUsers.Authenticated("google:1", clientIp: "203.0.113.10");
        var userCtx = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(userPrincipal));
        using var userTracker = new WorkspaceTabTracker(userCtx, workspaces.Instance, limiter);
        await userTracker.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(2, limiter.GetActiveCount("203.0.113.10"));
    }

    private sealed class DeferredAuthStateProvider(Task<AuthenticationState> task) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => task;
    }
}
