using Microsoft.Extensions.Logging.Abstractions;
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
    private static AudioJobScheduler CreateScheduler(AudioLimitsOptions? limits = null) =>
        new(limits ?? new AudioLimitsOptions(), NullLogger<AudioJobScheduler>.Instance);

    private static AudioLimitsOptions Limits(int concurrent, int queued) => new()
    {
        MaxConcurrentProcessingJobs = concurrent,
        MaxQueuedJobs = queued
    };

    [Fact]
    public async Task GuestIp_OverLaneCap_ThrowsAndReleasesSlot_OtherIpUnaffected()
    {
        var scheduler = CreateScheduler(new AudioLimitsOptions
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
        var scheduler = CreateScheduler(Limits(concurrent: 4, queued: 4));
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
        var scheduler = CreateScheduler(new AudioLimitsOptions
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
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 5));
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
        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Processing));

        gate.SetResult(true);
        await first;
        Assert.Equal(42, await second);

        Assert.Equal([AudioJobState.Queued, AudioJobState.Running, AudioJobState.Idle], states);
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_CancellingQueuedJobReleasesPendingWorkspaceAndEndsIdle()
    {
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 5));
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

        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Processing));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
        Assert.Equal([AudioJobState.Queued, AudioJobState.Idle], states);

        gate.SetResult(true);
        await first;

        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(secondWorkspace, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_IsolatesStateCallbackExceptions()
    {
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 1));
        var workspaceKey = WorkspaceKey.CreateGuest();
        var ct = TestContext.Current.CancellationToken;

        var result = await scheduler.RunAsync(
            workspaceKey,
            AudioJobKind.Processing,
            _ => Task.FromResult("ok"),
            _ => throw new InvalidOperationException("broken UI subscriber"),
            ct);

        Assert.Equal("ok", result);
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_RejectsWhenQueueIsFull()
    {
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 0));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
        Assert.Equal(UserFacingException.ServerBusyMessage, ex.Message);

        gate.SetResult(true);
        await first;
        Assert.True(await scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_DownloadsUseSeparateLane()
    {
        var scheduler = CreateScheduler(new AudioLimitsOptions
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
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 0));
        var workspaceKey = WorkspaceKey.CreateGuest();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scheduler.RunAsync<bool>(
                workspaceKey,
                AudioJobKind.Processing,
                _ => throw new InvalidOperationException("boom"),
                cancellationToken: ct));

        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
        Assert.True(await scheduler.RunAsync(workspaceKey, AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
    }

    [Fact]
    public async Task UserWorkspace_RunJobAsync_RaisesChangedAndEndsIdle()
    {
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 1));
        using var testWs = new TestWorkspace(jobScheduler: scheduler);
        var observed = new List<AudioJobState>();
        testWs.UserWorkspace.Changed += () => observed.Add(testWs.UserWorkspace.JobState);

        var result = await testWs.UserWorkspace.RunJobAsync(
            AudioJobKind.Processing,
            _ => Task.FromResult("done"),
            TestContext.Current.CancellationToken);

        Assert.Equal("done", result);
        Assert.Equal([AudioJobState.Running, AudioJobState.Idle], observed);
        Assert.Equal(AudioJobState.Idle, testWs.UserWorkspace.JobState);
    }

    [Fact]
    public async Task UserWorkspace_RejectsConcurrentSameKindJob()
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
        var scheduler = CreateScheduler(new AudioLimitsOptions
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
        Assert.Equal(503, busy.StatusCode);

        releasePeak.SetResult(true);
        Assert.True(await peakJob);
        Assert.True(await scheduler.RunUnscopedAsync(AudioJobKind.Peaks, _ => Task.FromResult(true), ct));
    }

    [Fact]
    public async Task GetQueuedCount_PeaksIsIndependentLane()
    {
        var scheduler = CreateScheduler(new AudioLimitsOptions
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

        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Peaks));
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Download));

        releasePeak.SetResult(true);
        await Task.WhenAll(peak1, peak2);
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Peaks));
    }

    [Fact]
    public async Task RunAsync_PeaksKind_ThrowsArgumentOutOfRange()
    {
        var scheduler = CreateScheduler();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Peaks, _ => Task.FromResult(true), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsync_QueueFull_ThrowsServerBusy()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 1));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);
        var queued = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct);

        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Processing));
        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
        Assert.Equal(503, ex.StatusCode);

        gate.SetResult(true);
        await Task.WhenAll(first, queued);
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));
    }

    [Fact]
    public async Task RunAsync_CancelWhileQueued_FreesQueueSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 1));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queuedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);
        var second = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(1), cancellationToken: queuedCts.Token);

        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Processing));
        await queuedCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(0, scheduler.GetQueuedCount(AudioJobKind.Processing));

        // Freed queue slot now accepts a third job instead of throwing ServerBusy.
        var third = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(3), cancellationToken: ct);
        Assert.Equal(1, scheduler.GetQueuedCount(AudioJobKind.Processing));

        gate.SetResult(true);
        await first;
        Assert.Equal(3, await third);
    }

    [Fact]
    public async Task RunAsync_QueuedJobsStartInFifoOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 4));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();

        var first = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);
        var q1 = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => { lock (order) { order.Add(1); } return Task.FromResult(1); }, cancellationToken: ct);
        var q2 = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => { lock (order) { order.Add(2); } return Task.FromResult(2); }, cancellationToken: ct);
        var q3 = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => { lock (order) { order.Add(3); } return Task.FromResult(3); }, cancellationToken: ct);

        Assert.Equal(3, scheduler.GetQueuedCount(AudioJobKind.Processing));
        gate.SetResult(true);
        await Task.WhenAll(first, q1, q2, q3);

        Assert.Equal([1, 2, 3], order);
    }

    [Fact]
    public async Task RunAsync_ReportsQueuedOnlyWhenWaiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler(Limits(concurrent: 1, queued: 2));
        var immediateStates = new List<AudioJobState>();

        await scheduler.RunAsync(
            WorkspaceKey.CreateGuest(),
            AudioJobKind.Processing,
            _ => Task.FromResult(true),
            state => immediateStates.Add(state),
            ct);

        Assert.Equal([AudioJobState.Running, AudioJobState.Idle], immediateStates);
    }

    [Fact]
    public async Task RunAsync_ZeroQueueLimit_RejectsBeyondConcurrency()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler(Limits(concurrent: 2, queued: 0));
        var g1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var g2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var t1 = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => g1.Task, cancellationToken: ct);
        var t2 = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => g2.Task, cancellationToken: ct);

        var busy = await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => Task.FromResult(true), cancellationToken: ct));
        Assert.Equal(503, busy.StatusCode);

        g1.SetResult(true);
        g2.SetResult(true);
        await Task.WhenAll(t1, t2);
    }
}
