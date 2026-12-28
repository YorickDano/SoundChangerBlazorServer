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
    public async Task ParallelFirstRead_UsesOneGuestKey()
    {
        var gate = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var context = new CircuitUserContext(new FakeAuthStateProvider(gate.Task));
        var readers = Enumerable.Range(0, 32).Select(_ => context.EnsureInitializedAsync()).ToArray();
        gate.SetResult(new AuthenticationState(new System.Security.Claims.ClaimsPrincipal()));

        var users = await Task.WhenAll(readers);

        Assert.True(WorkspaceKey.IsGuest(context.Current.WorkspaceKey));
        Assert.All(users, user => Assert.Same(context.Current, user));
    }

    [Fact]
    public void Current_ReadsAlreadyCompletedAuthenticationStateWithoutBlocking()
    {
        var principal = TestUsers.Authenticated("google:fast", "fast@example.com");
        var provider = FakeAuthStateProvider.ForPrincipal(principal);
        using var context = new CircuitUserContext(provider);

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
        using var context = new CircuitUserContext(provider);

        Assert.Throws<InvalidOperationException>(() => _ = context.Current);

        var initTask = context.EnsureInitializedAsync();
        var principal = TestUsers.Authenticated("google:async", "async@example.com");
        tcs.SetResult(new AuthenticationState(principal));

        var snapshot = await initTask;
        Assert.Equal("google:async", snapshot.UserId);
        Assert.Same(snapshot, context.Current);
    }

    [Fact]
    public async Task AuthStateBecomesAnonymous_RaisesSessionEnded()
    {
        var principal = TestUsers.Authenticated("google:live", "live@example.com");
        var provider = FakeAuthStateProvider.ForPrincipal(principal);
        using var context = new CircuitUserContext(provider);
        _ = context.Current;

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.SessionEnded += () => ended.TrySetResult();

        provider.SetPrincipal(TestUsers.Guest());

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(context.Current.IsAuthenticated);
        Assert.Null(context.Current.UserId);
        Assert.NotEqual(WorkspaceKey.ForUser("google:live"), context.Current.WorkspaceKey);
    }

    [Fact]
    public async Task AuthStateSameUser_DoesNotRaise()
    {
        var principal = TestUsers.Authenticated("google:same", "same@example.com");
        var provider = FakeAuthStateProvider.ForPrincipal(principal);
        using var context = new CircuitUserContext(provider);
        _ = context.Current;

        var raised = 0;
        context.SessionEnded += () => Interlocked.Increment(ref raised);

        provider.SetPrincipal(TestUsers.Authenticated("google:same", "same@example.com"));
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(0, raised);
    }
}
