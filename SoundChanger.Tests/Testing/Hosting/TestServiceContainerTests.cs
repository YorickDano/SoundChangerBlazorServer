using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Hosting;

public class TestServiceContainerTests
{
    [Fact]
    public async Task Host_UsesSingleSchedulerForWorkspaceAndDi()
    {
        using var host = new TestServiceContainer()
            .Configure<AudioLimitsOptions>(o =>
            {
                o.MaxConcurrentProcessingJobs = 1;
                o.MaxQueuedJobs = 0;
            });

        var scheduler = host.Get<AudioJobScheduler>();
        var workspace = (UserWorkspace)host.Workspace;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var workspaceJob = workspace.RunJobAsync(
            AudioJobKind.Processing,
            async token =>
            {
                started.TrySetResult();
                return await release.Task.WaitAsync(token);
            },
            ct);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await Assert.ThrowsAsync<SoundChanger.Core.Services.UserFacingException>(() =>
            scheduler.RunAsync(
                WorkspaceKey.CreateGuest(),
                AudioJobKind.Processing,
                _ => Task.FromResult(true),
                cancellationToken: ct));

        release.SetResult(true);
        Assert.True(await workspaceJob);
    }

    [Fact]
    public async Task Host_ScopedServicesDifferPerScope()
    {
        await using var host = new TestServiceContainer();

        await using var scope1 = host.CreateScope();
        await using var scope2 = host.CreateScope();

        var token1 = scope1.ServiceProvider.GetRequiredService<CircuitAntiforgeryToken>();
        var token2 = scope2.ServiceProvider.GetRequiredService<CircuitAntiforgeryToken>();
        Assert.NotSame(token1, token2);

        var ws1 = scope1.ServiceProvider.GetRequiredService<IUserWorkspace>();
        var ws2 = scope2.ServiceProvider.GetRequiredService<IUserWorkspace>();
        Assert.Same(ws1, ws2);
    }

    [Fact]
    public void Host_InvalidOptions_Throws()
    {
        using var host = new TestServiceContainer()
            .Configure<AudioLimitsOptions>(o => o.MaxUploadMegabytes = -1);

        Assert.Throws<OptionsValidationException>(() => host.Get<IOptions<AudioLimitsOptions>>().Value);
    }

    [Fact]
    public void Host_WithUserAfterBuild_Throws()
    {
        using var host = new TestServiceContainer();
        _ = host.Workspace;

        Assert.Throws<InvalidOperationException>(() => host.WithUser(FakeUserContext.Authenticated("google:late")));
    }
}
