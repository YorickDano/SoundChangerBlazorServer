using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class WorkspaceIdleCleanupServiceTests
{
    [Fact]
    public async Task ExecuteAsync_RunsCleanupPassDeterministicallyOnEachTimerTick()
    {
        var clock = new ObservableFakeTimeProvider();
        var passCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        workspaceManager
            .EvictIdleWorkspacesAsync(Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));
        workspaceManager
            .SweepOrphanedDirectoriesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                passCompleted.TrySetResult();
                return Task.FromResult(2);
            });

        var options = TestOptions.Workspace(o =>
        {
            o.CleanupIntervalMinutes = 10;
            o.GuestIdleTimeoutMinutes = 60;
            o.UserIdleTimeoutMinutes = 360;
        });

        using var service = new WorkspaceIdleCleanupService(
            workspaceManager,
            Options.Create(options),
            clock);

        var ct = TestContext.Current.CancellationToken;
        await service.StartAsync(ct);
        await clock.WaitForTimerRegistrationAsync(ct);

        clock.Advance(TimeSpan.FromMinutes(10));
        await passCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        await service.StopAsync(ct);

        await workspaceManager.Received(1).EvictIdleWorkspacesAsync(
            TimeSpan.FromMinutes(60),
            TimeSpan.FromMinutes(360),
            Arg.Any<CancellationToken>());
        await workspaceManager.Received(1).SweepOrphanedDirectoriesAsync(
            TimeSpan.FromMinutes(60),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunCleanupPassAsync_SwallowsTransientExceptionsWithoutCrashingService()
    {
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        workspaceManager
            .EvictIdleWorkspacesAsync(Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("disk busy"));

        using var service = new WorkspaceIdleCleanupService(
            workspaceManager,
            Options.Create(TestOptions.Workspace()),
            TestOptions.Clock());

        var exception = await Record.ExceptionAsync(() =>
            service.RunCleanupPassAsync(TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }
}
