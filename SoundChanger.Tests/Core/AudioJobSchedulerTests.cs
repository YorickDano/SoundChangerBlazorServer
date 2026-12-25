using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioJobSchedulerTests
{
    private static AudioLimitsOptions Limits(int concurrent, int queued) => new()
    {
        MaxConcurrentProcessingJobs = concurrent,
        MaxQueuedJobs = queued
    };

    [Fact]
    public async Task GuestIp_OverLaneCap_ThrowsAndReleasesSlot_OtherIpUnaffected()
    {
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxLaneJobsPerGuestIp = 1, MaxConcurrentDownloads = 2
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        var first = scheduler.RunAsync("a", AudioJobKind.Download, _ => gate.Task, cancellationToken: ct, clientKey: "ip:1");
        Task<bool> Start(string client, AudioJobKind kind = AudioJobKind.Download) =>
            scheduler.RunAsync("b", kind, _ => Task.FromResult(true), cancellationToken: ct, clientKey: client);

        var error = await Assert.ThrowsAsync<UserFacingException>(() => Start("ip:1"));
        Assert.Equal(UserFacingException.TooManyJobsFromNetwork().Message, error.Message);
        Assert.True(await Start("ip:2"));
        Assert.True(await Start("ip:1", AudioJobKind.Processing));
        gate.SetResult(true);
        await first;
        Assert.True(await Start("ip:1"));
    }

    [Fact]
    public async Task RunAsync_RejectsSecondJobForSameWorkspaceInSameLane()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 4, queued: 4));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspaceKey = WorkspaceKey.CreateGuest();
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
        Assert.Equal(UserFacingException.WorkspaceBusyMessage, ex.Message);

        gate.SetResult(true);
        Assert.True(await first);

        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_AllowsOneDownloadAndOneProcessingConcurrentlyPerWorkspace()
    {
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 2,
            MaxConcurrentDownloads = 2,
            MaxQueuedJobs = 2
        });
        var processingGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspaceKey = WorkspaceKey.CreateGuest();
        var ct = TestContext.Current.CancellationToken;

        var processing = scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => processingGate.Task, cancellationToken: ct);
        var download = scheduler.RunAsync(workspaceKey, AudioJobKind.Download, _ => downloadGate.Task, cancellationToken: ct);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunAsync(workspaceKey, AudioJobKind.Download, _ => Task.FromResult(true), cancellationToken: ct));

        processingGate.SetResult(true);
        downloadGate.SetResult(true);

        Assert.True(await processing);
        Assert.True(await download);
    }

    [Fact]
    public async Task RunAsync_QueuesBeyondConcurrencyAndReportsStates()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 5));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new List<AudioJobState>();
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);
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
            },
            ct);

        Assert.False(second.IsCompleted);
        Assert.Equal(2, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Processing));

        gate.SetResult(true);
        await first;
        Assert.Equal(42, await second);

        Assert.Equal([AudioJobState.Queued, AudioJobState.Running, AudioJobState.Idle], states);
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
    }

    [Fact]
    public async Task RunAsync_CancellingQueuedJobReleasesPendingWorkspaceAndEndsIdle()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 5));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var secondWorkspace = WorkspaceKey.CreateGuest();
        var states = new List<AudioJobState>();
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);
        var second = scheduler.RunAsync(
            secondWorkspace,
            AudioJobKind.Processing,
            _ => Task.FromResult(42),
            state =>
            {
                lock (states)
                {
                    states.Add(state);
                }
            },
            cts.Token);

        Assert.Equal(2, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.Equal(1, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.Equal([AudioJobState.Queued, AudioJobState.Idle], states);

        gate.SetResult(true);
        await first;

        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(secondWorkspace, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_IsolatesStateCallbackExceptions()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 1));
        var workspaceKey = WorkspaceKey.CreateGuest();
        var ct = TestContext.Current.CancellationToken;

        var result = await scheduler.RunAsync(
            workspaceKey,
            AudioJobKind.Processing,
            _ => Task.FromResult("ok"),
            _ => throw new InvalidOperationException("broken UI subscriber"),
            ct);

        Assert.Equal("ok", result);
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_RejectsWhenQueueIsFull()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 0));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
        Assert.Equal(UserFacingException.ServerBusyMessage, ex.Message);

        gate.SetResult(true);
        await first;
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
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
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var processing = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        Assert.True(await scheduler.RunAsync(
            WorkspaceKey.CreateGuest(),
            AudioJobKind.Download,
            _ => Task.FromResult(true),
            cancellationToken: ct));

        gate.SetResult(true);
        await processing;
    }

    [Fact]
    public async Task RunAsync_ReleasesSlotsWhenJobFails()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 0));
        var workspaceKey = WorkspaceKey.CreateGuest();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scheduler.RunAsync<bool>(
                workspaceKey,
                AudioJobKind.Processing,
                _ => throw new InvalidOperationException("boom"),
                cancellationToken: ct));

        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task UserWorkspace_RunJobAsync_RaisesJobStateChangedAndEndsIdle()
    {
        using var scheduler = new AudioJobScheduler(Limits(concurrent: 1, queued: 1));
        using var testWs = new TestWorkspace(jobScheduler: scheduler);
        var observed = new List<AudioJobState>();
        testWs.UserWorkspace.JobStateChanged += () => observed.Add(testWs.UserWorkspace.JobState);

        var result = await testWs.UserWorkspace.RunJobAsync(
            AudioJobKind.Processing,
            _ => Task.FromResult("done"),
            TestContext.Current.CancellationToken);

        Assert.Equal("done", result);
        Assert.Equal([AudioJobState.Running, AudioJobState.Idle], observed);
        Assert.Equal(AudioJobState.Idle, testWs.UserWorkspace.JobState);
    }

    [Fact]
    public async Task UserWorkspace_FallbackWithoutScheduler_RejectsConcurrentSameKindJob()
    {
        using var testWs = new TestWorkspace();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = testWs.UserWorkspace.RunJobAsync(AudioJobKind.Processing, _ => gate.Task, ct);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.UserWorkspace.RunJobAsync(AudioJobKind.Processing, _ => Task.FromResult(true), ct));

        Assert.True(await testWs.UserWorkspace.RunJobAsync(AudioJobKind.Download, _ => Task.FromResult(true), ct));

        gate.SetResult(true);
        Assert.True(await first);
        Assert.Equal(AudioJobState.Idle, testWs.UserWorkspace.JobState);
    }

    [Fact]
    public async Task RunUnscopedAsync_PeaksLaneSaturated_ProcessingJobStillStarts()
    {
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentPeakJobs = 1,
            MaxQueuedPeakJobs = 0,
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        });
        var peakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePeak = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var peakJob = scheduler.RunUnscopedAsync(
            AudioJobKind.Peaks,
            _ =>
            {
                peakStarted.TrySetResult();
                return releasePeak.Task;
            },
            ct);

        await peakStarted.Task.WaitAsync(ct);

        var processingResult = await scheduler.RunAsync(
            WorkspaceKey.CreateGuest(),
            AudioJobKind.Processing,
            _ => Task.FromResult("ok"),
            cancellationToken: ct);
        Assert.Equal("ok", processingResult);

        var busy = await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunUnscopedAsync(AudioJobKind.Peaks, _ => Task.FromResult(true), ct));
        Assert.True(busy.IsServerBusy);

        releasePeak.SetResult(true);
        Assert.True(await peakJob);
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Peaks));
    }

    [Fact]
    public async Task GetActiveAndQueuedCount_PeaksIsIndependentLane()
    {
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentPeakJobs = 1,
            MaxQueuedPeakJobs = 2,
            MaxConcurrentProcessingJobs = 1,
            MaxConcurrentDownloads = 1
        });
        var peakStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePeak = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var peak1 = scheduler.RunUnscopedAsync(
            AudioJobKind.Peaks,
            _ =>
            {
                peakStarted.TrySetResult();
                return releasePeak.Task;
            },
            ct);
        await peakStarted.Task.WaitAsync(ct);

        var peak2 = scheduler.RunUnscopedAsync(AudioJobKind.Peaks, _ => Task.FromResult(true), ct);

        Assert.Equal(2, scheduler.GetActiveAndQueuedCount(AudioJobKind.Peaks));
        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Peaks));
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Processing));
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Download));

        releasePeak.SetResult(true);
        await Task.WhenAll(peak1, peak2);
        Assert.Equal(0, scheduler.GetActiveAndQueuedCount(AudioJobKind.Peaks));
    }

    [Fact]
    public async Task RunAsync_PeaksKind_ThrowsArgumentOutOfRange()
    {
        using var scheduler = new AudioJobScheduler();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Peaks, _ => Task.FromResult(true), cancellationToken: TestContext.Current.CancellationToken));
    }
}
