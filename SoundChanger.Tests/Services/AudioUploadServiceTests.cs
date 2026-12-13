using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class AudioUploadServiceTests
{
    [Fact]
    public async Task SaveUploadAsync_RejectsFilesLargerThanUploadLimitWithoutCreatingWorkspaceDirectory()
    {
        using var workspaces = new TestWorkspaceManager(limits: TestOptions.AudioLimits(o => o.MaxUploadMegabytes = 0.001));
        var workspace = workspaces.CreateGuestWorkspace(out _);
        var uploads = new AudioUploadService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.SaveUploadAsync(FakeBrowserFile.FromBytes("big.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(workspace.RootPath));
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsQuotaExceededUploadWithoutCreatingWorkspaceDirectory()
    {
        using var workspaces = new TestWorkspaceManager(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.001));
        var workspace = workspaces.CreateGuestWorkspace(out _);
        var uploads = new AudioUploadService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.SaveUploadAsync(FakeBrowserFile.FromBytes("over-quota.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(workspace.RootPath));
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsFilesOverRemainingQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.01));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 8 * 1024);
        var uploads = new AudioUploadService(testWs.UserWorkspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.SaveUploadAsync(FakeBrowserFile.FromBytes("song.mp3", 4 * 1024), TestContext.Current.CancellationToken));

        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsAndDeletesTracksLongerThanLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01));
        var uploads = new AudioUploadService(testWs.UserWorkspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.SaveUploadAsync(FakeBrowserFile.FromWave("long.wav", seconds: 1.5), TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    public async Task SaveUploadAsync_AcceptsFileWithinLimitsAndRecordsDuration()
    {
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService(testWs.UserWorkspace);

        var stored = await uploads.SaveUploadAsync(
            FakeBrowserFile.FromWave("short.wav", seconds: 1.5),
            TestContext.Current.CancellationToken);

        Assert.True(File.Exists(stored.FullPath));
        Assert.InRange(stored.Duration.TotalSeconds, 1.4, 1.6);
        Assert.True(stored.SampleRateHz > 0);
        Assert.True(stored.Channels > 0);
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsUnreadableAudioAndDeletesFile()
    {
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService(testWs.UserWorkspace);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            uploads.SaveUploadAsync(FakeBrowserFile.FromBytes("corrupt.wav", 128, "audio/wav"), TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    public async Task SaveUploadAsync_NonMp3Wav_RejectsTooLongTrackBeforeQueueingConversion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var testWs = new TestWorkspace(
                limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01),
                jobScheduler: scheduler);
            var uploads = new AudioUploadService(testWs.UserWorkspace);

            var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
                uploads.SaveUploadAsync(FakeBrowserFile.FromAiff("long.aiff", seconds: 1.5), ct));

            Assert.Contains("min", ex.Message, StringComparison.Ordinal);
            Assert.Empty(testWs.Files);
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }
}
