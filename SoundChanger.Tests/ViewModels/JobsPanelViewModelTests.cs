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
    public async Task Open_ClearsLaunchNotice_AndCancellingDoesNotNotify()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new TestServiceContainer();
        var jobQueue = harness.Get<AudioJobQueue>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Downloader.OnDownloadWithProgress = async (_, _, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new OperationCanceledException(token);
        };

        using var vm = new JobsPanelViewModel(new FakeNavigationManager());
        vm.Attach(harness.Workspace);

        var handle = jobQueue.EnqueueYoutubeDownload(harness.Workspace, "ggggggggggg", "Cancellable Track");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        Assert.NotNull(vm.LaunchNotice);
        vm.Open();
        Assert.True(vm.IsOpen);
        Assert.Null(vm.LaunchNotice);

        vm.Cancel(handle.Id);
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromWorkspace();

        Assert.Empty(vm.TakePendingNotifications());
    }

    [Theory]
    [InlineData("enabled", true, true)]
    [InlineData("disabled", false, true)]
    [InlineData("denied", false, true)]
    [InlineData("unsupported", false, false)]
    [InlineData("garbage", false, false)]
    [InlineData(null, false, false)]
    public void SetNotificationState_NormalizesKnownStates(string? raw, bool expectedEnabled, bool expectedVisible)
    {
        using var vm = new JobsPanelViewModel(new FakeNavigationManager());

        vm.SetNotificationState(raw);

        Assert.Equal(expectedEnabled, vm.NotificationsEnabled);
        Assert.Equal(expectedVisible, vm.ShowNotificationToggle);
    }
}
