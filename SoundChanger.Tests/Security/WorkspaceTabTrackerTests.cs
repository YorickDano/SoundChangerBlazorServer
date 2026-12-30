using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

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

        using var services = TrackerServices(workspaces);
        using var tracker = CreateTracker(services, userContext);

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

        using var services = TrackerServices(workspaces);
        using var tracker = CreateTracker(services, userContext);

        var openTask = tracker.OnCircuitOpenedAsync(null!, ct);
        await tracker.OnCircuitClosedAsync(null!, ct);
        gate.SetResult(new AuthenticationState(principal));

        await openTask;

        Assert.Equal(0, workspace.ActiveTabs);
    }

    [Fact]
    public async Task CircuitLimiter_RejectsExcessGuestCircuitsPerIpAndReleasesOnClose()
    {
        var limits = TestOptions.AudioLimits(o => o.MaxGuestCircuitsPerIp = 2);
        using var workspaces = new TestWorkspaceManager(limits: limits);
        using var services = TrackerServices(workspaces, limits);
        var limiter = services.Get<CircuitLimiter>();
        var admission = new CircuitAdmission();
        var ct = TestContext.Current.CancellationToken;

        var guestKey = WorkspaceKey.CreateGuest();
        var guestPrincipal = TestUsers.Guest(guestKey, clientIp: "203.0.113.10");

        var ctx1 = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(guestPrincipal));
        var ctx2 = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(guestPrincipal));
        var ctx3 = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(guestPrincipal));
        using var tracker1 = CreateTracker(services, ctx1);
        using var tracker2 = CreateTracker(services, ctx2);
        using var tracker3 = CreateTracker(services, ctx3, admission);

        await tracker1.OnCircuitOpenedAsync(null!, ct);
        await tracker2.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(2, limiter.GetActiveCount("ip:203.0.113.10"));

        await tracker3.OnCircuitOpenedAsync(null!, ct);
        Assert.True(admission.IsRejected);
        Assert.Equal(2, limiter.GetActiveCount("ws:" + guestKey));
        Assert.Equal(2, limiter.GetActiveCount("ip:203.0.113.10"));

        // Closing one circuit frees a slot for the next guest circuit.
        await tracker1.OnCircuitClosedAsync(null!, ct);
        Assert.Equal(1, limiter.GetActiveCount("ip:203.0.113.10"));
        using var replacement = CreateTracker(services, ctx3);
        await replacement.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(2, limiter.GetActiveCount("ip:203.0.113.10"));

        // Signed-in users are never blocked by the guest circuit cap.
        var userPrincipal = TestUsers.Authenticated("google:1", clientIp: "203.0.113.10");
        var userCtx = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(userPrincipal));
        using var userTracker = CreateTracker(services, userCtx);
        await userTracker.OnCircuitOpenedAsync(null!, ct);
        Assert.Equal(2, limiter.GetActiveCount("ip:203.0.113.10"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NinthCircuit_OnlyRejectsSameWorkspace(bool authenticated)
    {
        using var manager = new TestWorkspaceManager();
        var limits = new AudioLimitsOptions();
        using var services = TrackerServices(manager, limits);
        var limiter = services.Get<CircuitLimiter>();
        var guestKey = WorkspaceKey.CreateGuest();
        var opened = new List<WorkspaceTabTracker>();
        try
        {
            for (int i = 0; i < 10; i++)
            {
                var principal = authenticated
                    ? TestUsers.Authenticated(i == 9 ? "google:other" : "google:me")
                    : TestUsers.Guest(i == 9 ? WorkspaceKey.CreateGuest() : guestKey, clientIp: "192.0.2.1");
                var ctx = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(principal));
                var admission = new CircuitAdmission();
                var tracker = CreateTracker(services, ctx, admission);
                opened.Add(tracker);
                await tracker.OnCircuitOpenedAsync(null!, TestContext.Current.CancellationToken);
                Assert.Equal(i == 8, admission.IsRejected);
            }
            Assert.Equal(authenticated ? 0 : 9, limiter.GetActiveCount("ip:192.0.2.1"));
        }
        finally
        {
            opened.ForEach(t => t.Dispose());
        }
    }

    [Fact]
    public async Task GetOrCreateRejects_ReleasesLease_SetsAdmissionMessage()
    {
        var limits = new AudioLimitsOptions { MaxGuestWorkspacesPerIp = 1 };
        using var manager = new TestWorkspaceManager(limits: limits);
        using var tab = manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "192.0.2.1").OpenTab();
        var ctx = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(TestUsers.Guest(clientIp: "192.0.2.1")));
        using var services = TrackerServices(manager, limits);
        var limiter = services.Get<CircuitLimiter>();
        var admission = new CircuitAdmission();
        using var tracker = CreateTracker(services, ctx, admission);
        await tracker.OnCircuitOpenedAsync(null!, TestContext.Current.CancellationToken);
        Assert.True(admission.IsRejected);
        Assert.Equal(0, limiter.GetActiveCount("ip:192.0.2.1"));
        Assert.Equal(0, limiter.GetActiveCount("ws:" + ctx.Current.WorkspaceKey));
    }

    [Fact]
    public async Task InboundActivity_MarksWorkspaceActive()
    {
        using var manager = new TestWorkspaceManager();
        var workspace = (UserWorkspace)manager.CreateGuestWorkspace(out var key);
        var ctx = new CircuitUserContext(FakeAuthStateProvider.ForPrincipal(TestUsers.Guest(key)));
        using var services = TrackerServices(manager, workspace.Limits);
        using var tracker = CreateTracker(services, ctx);
        await tracker.OnCircuitOpenedAsync(null!, TestContext.Current.CancellationToken);
        manager.Clock.Advance(TimeSpan.FromMinutes(10));
        await tracker.CreateInboundActivityHandler(_ => Task.CompletedTask)(null!);
        Assert.Equal(manager.Clock.GetUtcNow(), workspace.LastAccessedUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionEnded_BlocksFurtherActivityWithoutBrowserReload(bool switchAccount)
    {
        using var manager = new TestWorkspaceManager();
        using var services = TrackerServices(manager);
        var original = TestUsers.Authenticated("google:original");
        var provider = FakeAuthStateProvider.ForPrincipal(original);
        using var context = new CircuitUserContext(provider);
        using var tracker = CreateTracker(services, context);
        var calls = 0;
        var dispatch = tracker.CreateInboundActivityHandler(_ =>
        {
            calls++;
            return Task.CompletedTask;
        });

        await tracker.OnCircuitOpenedAsync(null!, TestContext.Current.CancellationToken);
        var workspace = (UserWorkspace)manager.Instance.GetOrCreate(context.Current.WorkspaceKey);
        await dispatch(null!);
        Assert.Equal(1, calls);
        var lastActive = workspace.LastAccessedUtc;
        manager.Clock.Advance(TimeSpan.FromMinutes(2));

        provider.SetPrincipal(switchAccount ? TestUsers.Authenticated("google:other") : TestUsers.Guest());
        await dispatch(null!);
        // A reconnect must not revive the old circuit, even for the same account.
        provider.SetPrincipal(original);
        await dispatch(null!);

        Assert.Equal(1, calls);
        Assert.Equal(lastActive, workspace.LastAccessedUtc);
        Assert.False(context.Current.IsAuthenticated);
    }

    [Fact]
    public async Task Tracker_UsesWorkspaceAlreadyResolvedInCircuitScope()
    {
        using var services = new TestServiceContainer();
        using var context = new CircuitUserContext(FakeAuthStateProvider.Anonymous());
        var workspace = services.Get<IUserWorkspace>();
        using var tracker = new WorkspaceTabTracker(context, services.Services, new CircuitLimiter(),
            new CircuitAdmission(), workspace.Limits);

        await tracker.OnCircuitOpenedAsync(null!, TestContext.Current.CancellationToken);

        Assert.Equal(1, ((UserWorkspace)services.Workspace).ActiveTabs);
    }

    private static TrackerHost TrackerServices(TestWorkspaceManager manager, AudioLimitsOptions? limits = null) =>
        new(manager, limits);

    private sealed class TrackerHost : IDisposable
    {
        private readonly TestWorkspaceManager _manager;
        private readonly TestServiceContainer _container;
        private readonly DisposableBag _disposables = new();

        public TrackerHost(TestWorkspaceManager manager, AudioLimitsOptions? limits)
        {
            _manager = manager;
            _container = new TestServiceContainer(manager.Clock);
            if (limits is not null)
            {
                _container.Replace(limits);
            }

            _container.Replace(new CircuitLimiter());
        }

        public T Get<T>() where T : notnull => _container.Get<T>();

        public IServiceProvider CreateCircuit(CircuitUserContext context)
        {
            var provider = _disposables.Track(new ServiceCollection()
                .AddScoped<IUserWorkspace>(_ => _manager.Instance.GetOrCreate(context.Current.WorkspaceKey, context.Current.ClientIp))
                .BuildServiceProvider());
            return _disposables.Track(provider.CreateScope()).ServiceProvider;
        }

        public void Dispose()
        {
            _disposables.Dispose();
            _container.Dispose();
        }
    }

    private static WorkspaceTabTracker CreateTracker(
        TrackerHost services, CircuitUserContext context, CircuitAdmission? admission = null) =>
        new(context, services.CreateCircuit(context), services.Get<CircuitLimiter>(),
            admission ?? new CircuitAdmission(), services.Get<AudioLimitsOptions>());

    private sealed class DeferredAuthStateProvider(Task<AuthenticationState> task) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => task;
    }
}
