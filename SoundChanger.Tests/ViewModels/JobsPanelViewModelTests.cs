using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public sealed class JobsPanelViewModelTests
{
    [Fact]
    public async Task HasUnreadFailure_ClearsAfterNewerJobCompletes_AndReappearsOnLaterFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new TestServiceContainer();
        var nav = new FakeNavigationManager();
        using var vm = new JobsPanelViewModel(nav);
        vm.Attach(harness.Workspace);

        var jobQueue = harness.Get<AudioJobQueue>();

        // 1. First job fails -> red failure state.
        harness.Downloader.OnDownloadWithProgress = (_, _, _, _) =>
            Task.FromException<(YoutubeTrack, string)>(new UserFacingException("Download blocked."));
        var failedFirst = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "aaaaaaaaaaa", "Broken Track");
        await failedFirst.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        Assert.True(vm.HasUnreadFailure);
        Assert.True(vm.ShowPillFailureState);
        Assert.Equal("is-failed", vm.PillDotClass);

        // 2. Second job starts running -> active pill is NOT red while running.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Downloader.OnDownloadWithProgress = async (videoId, dir, _, token) =>
        {
            await gate.Task.WaitAsync(token);
            var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
            return (new YoutubeTrack { Id = videoId, Title = "Working Track" }, file);
        };

        var succeededSecond = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "bbbbbbbbbbb", "Working Track");
        vm.SyncFromWorkspace();

        Assert.False(vm.ShowPillFailureState);
        Assert.NotEqual("is-failed", vm.PillDotClass);

        gate.SetResult();
        await succeededSecond.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        // 3. Subsequent success clears the red icon even without opening the Jobs popover.
        Assert.False(vm.HasUnreadFailure);
        Assert.False(vm.ShowPillFailureState);
        Assert.Equal("is-done", vm.PillDotClass);

        // 4. A brand-new failure later turns the indicator red again (even with same clock tick).
        harness.Downloader.OnDownloadWithProgress = (_, _, _, _) =>
            Task.FromException<(YoutubeTrack, string)>(new UserFacingException("Network lost."));
        var failedThird = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "ccccccccccc", "Later Broken Track");
        await failedThird.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        Assert.True(vm.HasUnreadFailure);
        Assert.True(vm.ShowPillFailureState);
        Assert.Equal("is-failed", vm.PillDotClass);
    }

    [Fact]
    public async Task HasUnreadFailure_OrdersCrossLaneJobsByCompletionTime_NotEnqueueOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new TestServiceContainer();
        var jobQueue = harness.Get<AudioJobQueue>();

        // Enqueue Job A on Download lane at t=0, hold it open.
        var downloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Downloader.OnDownloadWithProgress = async (videoId, dir, _, token) =>
        {
            await downloadGate.Task.WaitAsync(token);
            var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
            return (new YoutubeTrack { Id = videoId, Title = "Slow Success" }, file);
        };
        var jobA = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "11111111111", "Slow Success");

        // Enqueue Job B on Processing lane at t=1 and fail it at t=2 (missing track id -> fails immediately).
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var missingSource = AudioFile.FromFilePath(Path.Combine(harness.Workspace.RootPath, "missing.wav")) with { Id = 999999 };
        var jobB = jobQueue.EnqueueApplyEffects(harness.Workspace, missingSource, AudioEffectsSettings.Default);
        await jobB.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Now complete Job A LATER at t=5.
        harness.Clock.Advance(TimeSpan.FromSeconds(4));
        downloadGate.SetResult();
        await jobA.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Fresh Attach (page reload / new tab) must see Job A's later success clear Job B's earlier failure.
        using var attachedVm = new JobsPanelViewModel(new FakeNavigationManager());
        attachedVm.Attach(harness.Workspace);
        Assert.False(attachedVm.HasUnreadFailure);
        Assert.Equal("is-done", attachedVm.PillDotClass);

        // Simultaneous sync from before either finished must also clear failure because Job A finished later.
        using var syncedVm = new JobsPanelViewModel(new FakeNavigationManager());
        syncedVm.Attach(null);
        syncedVm.Attach(harness.Workspace);
        syncedVm.SyncFromWorkspace();
        Assert.False(syncedVm.HasUnreadFailure);
        Assert.Equal("is-done", syncedVm.PillDotClass);
    }

    [Fact]
    public async Task Notifications_OnlyFireOnNewTransitions_NotPreExistingJobs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new TestServiceContainer();
        var jobQueue = harness.Get<AudioJobQueue>();

        // Complete a job BEFORE attaching JobsPanelViewModel (simulates reload/navigation).
        harness.Downloader.OnDownloadWithProgress = (videoId, dir, _, _) =>
        {
            var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
            return Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Old Track" }, file));
        };
        var oldJob = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "ddddddddddd", "Old Track");
        await oldJob.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);

        using var vm = new JobsPanelViewModel(new FakeNavigationManager());
        vm.Attach(harness.Workspace);
        vm.SyncFromWorkspace();

        Assert.Empty(vm.TakePendingNotifications());

        // Start a new download after attach -> sets launch notice & pulse, then notifies on completion.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Downloader.OnDownloadWithProgress = async (videoId, dir, _, token) =>
        {
            await gate.Task.WaitAsync(token);
            var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
            return (new YoutubeTrack { Id = videoId, Title = "Fresh Track" }, file);
        };

        var newJob = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "eeeeeeeeeee", "Fresh Track");
        vm.SyncFromWorkspace();

        Assert.NotNull(vm.LaunchNotice);
        Assert.Equal(newJob.Id, vm.LaunchNotice!.JobId);
        Assert.Equal("Fresh Track", vm.LaunchNotice.Title);
        Assert.Equal(1, vm.ActivityPulseGeneration);
        Assert.Empty(vm.TakePendingNotifications());

        gate.SetResult();
        await newJob.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        Assert.Null(vm.LaunchNotice);
        var notification = Assert.Single(vm.TakePendingNotifications());
        Assert.Equal("Track ready in Studio", notification.Title);
        Assert.Equal("Fresh Track", notification.Body);
        Assert.Empty(vm.TakePendingNotifications());

        // Failed job notifies with error reason.
        harness.Downloader.OnDownloadWithProgress = (_, _, _, _) =>
            Task.FromException<(YoutubeTrack, string)>(new UserFacingException("Age restricted."));
        var failJob = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "fffffffffff", "Restricted Track");
        await failJob.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        var failNotification = Assert.Single(vm.TakePendingNotifications());
        Assert.Equal("Job failed", failNotification.Title);
        Assert.Contains("Restricted Track", failNotification.Body);
        Assert.Contains("Age restricted.", failNotification.Body);
    }

    [Fact]
    public async Task LaunchNotice_AutoDismissesAfterDuration_AndCancelsOnToggle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new TestServiceContainer();
        var jobQueue = harness.Get<AudioJobQueue>();
        var timerClock = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Downloader.OnDownloadWithProgress = async (_, _, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new OperationCanceledException(token);
        };

        using var vm = new JobsPanelViewModel(new FakeNavigationManager(), timerClock);
        var stateChangedCount = 0;
        vm.StateChanged += () => Interlocked.Increment(ref stateChangedCount);
        vm.Attach(harness.Workspace);

        var handle = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "ggggggggggg", "Timed Track");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        Assert.NotNull(vm.LaunchNotice);

        var beforeAdvance = Volatile.Read(ref stateChangedCount);
        timerClock.Advance(JobsPanelViewModel.LaunchToastDuration);

        Assert.Null(vm.LaunchNotice);
        Assert.True(Volatile.Read(ref stateChangedCount) > beforeAdvance);

        vm.Cancel(handle.Id);
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();
        Assert.Empty(vm.TakePendingNotifications());
    }

    [Theory]
    [InlineData("enabled", BrowserNotificationState.Enabled, true, false, true)]
    [InlineData("disabled", BrowserNotificationState.Disabled, false, false, true)]
    [InlineData("denied", BrowserNotificationState.Denied, false, true, true)]
    [InlineData("unsupported", BrowserNotificationState.Unsupported, false, false, false)]
    [InlineData("garbage", BrowserNotificationState.Unsupported, false, false, false)]
    [InlineData(null, BrowserNotificationState.Unsupported, false, false, false)]
    public void SetNotificationState_NormalizesKnownStates(
        string? raw,
        BrowserNotificationState expectedState,
        bool expectedEnabled,
        bool expectedDenied,
        bool expectedVisible)
    {
        using var vm = new JobsPanelViewModel(new FakeNavigationManager());

        vm.SetNotificationState(raw);

        Assert.Equal(expectedState, vm.NotificationState);
        Assert.Equal(expectedEnabled, vm.NotificationsEnabled);
        Assert.Equal(expectedDenied, vm.IsNotificationsDenied);
        Assert.Equal(expectedVisible, vm.ShowNotificationToggle);
    }
}
