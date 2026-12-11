using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class AudioJobSchedulerTests
{
    private static AudioLimitsOptions Limits(int concurrent, int queued) => new()
    {
        MaxConcurrentProcessingJobs = concurrent,
        MaxQueuedJobs = queued
    };

    [Fact]
    public async Task RunAsync_RejectsSecondJobForSameWorkspace()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 4, queued: 4));
        var gate = new TaskCompletionSource<bool>();
        var workspaceKey = WorkspaceKey.CreateGuest();

        var first = scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => gate.Task);

        var ex = await Assert.ThrowsAsync<AudioJobRejectedException>(() =>
            scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true)));
        Assert.Equal(AudioJobRejectedException.WorkspaceBusyMessage, ex.Message);

        gate.SetResult(true);
        Assert.True(await first);

        // The workspace slot is released once the first job finishes.
        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true)));
    }

    [Fact]
    public async Task RunAsync_QueuesBeyondConcurrencyAndReportsStates()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 5));
        var gate = new TaskCompletionSource<bool>();
        var states = new List<AudioJobState>();

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task);
        var second = scheduler.RunAsync(
            WorkspaceKey.CreateGuest(),
            AudioJobKind.Processing,
            _ => Task.FromResult(42),
            state =>
            {
                lock (states)
                {
                    states.Add(state);
                }
            });

        Assert.False(second.IsCompleted);
        Assert.Equal(2, scheduler.GetPendingCount(AudioJobKind.Processing));

        gate.SetResult(true);
        await first;
        Assert.Equal(42, await second);

        Assert.Equal(new[] { AudioJobState.Queued, AudioJobState.Running, AudioJobState.Idle }, states);
        Assert.Equal(0, scheduler.GetPendingCount(AudioJobKind.Processing));
    }

    [Fact]
    public async Task RunAsync_RejectsWhenQueueIsFull()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 0));
        var gate = new TaskCompletionSource<bool>();

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task);

        var ex = await Assert.ThrowsAsync<AudioJobRejectedException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true)));
        Assert.Equal(AudioJobRejectedException.ServerBusyMessage, ex.Message);

        gate.SetResult(true);
        await first;
        Assert.Equal(0, scheduler.GetPendingCount(AudioJobKind.Processing));
    }

    [Fact]
    public async Task RunAsync_DownloadsUseSeparateLane()
    {
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxConcurrentDownloads = 1,
            MaxQueuedJobs = 0
        });
        var gate = new TaskCompletionSource<bool>();

        var processing = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task);

        Assert.True(await scheduler.RunAsync(
            WorkspaceKey.CreateGuest(),
            AudioJobKind.Download,
            _ => Task.FromResult(true)));

        gate.SetResult(true);
        await processing;
    }

    [Fact]
    public async Task RunAsync_ReleasesSlotsWhenJobFails()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 0));
        var workspaceKey = WorkspaceKey.CreateGuest();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scheduler.RunAsync<bool>(workspaceKey, AudioJobKind.Processing, _ => throw new InvalidOperationException("boom")));

        Assert.Equal(0, scheduler.GetPendingCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true)));
    }

    [Fact]
    public async Task UserWorkspace_RunJobAsync_RaisesJobStateChangedAndEndsIdle()
    {
        using var temp = new TempDirectory();
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 1));
        using var workspace = new UserWorkspace(
            WorkspaceKey.CreateGuest(),
            temp.Path,
            new NullYoutubeDownloader(),
            jobScheduler: scheduler);
        var observed = new List<AudioJobState>();
        workspace.JobStateChanged += () => observed.Add(workspace.JobState);

        var result = await workspace.RunJobAsync(AudioJobKind.Processing, _ => Task.FromResult("done"));

        Assert.Equal("done", result);
        Assert.Equal(new[] { AudioJobState.Running, AudioJobState.Idle }, observed);
        Assert.Equal(AudioJobState.Idle, workspace.JobState);
    }
}
