using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class CutterServiceTests
{
    [Fact]
    public async Task LoadAndDelete_IsolatesCutsStrictlyPerWorkspace()
    {
        using var workspaces = new TestWorkspaceManager();
        var ct = TestContext.Current.CancellationToken;

        var wsA = workspaces.CreateGuestWorkspace(out _);
        var wsB = workspaces.CreateGuestWorkspace(out _);
        workspaces.AddWaveTrack(wsA, "songA.wav", seconds: 2.0);
        workspaces.AddWaveTrack(wsB, "songB.wav", seconds: 2.0);

        var cutterA = new CutterService(wsA);
        var cutterB = new CutterService(wsB);

        var cutB = await cutterB.CutAsync(
            wsB.AudioService.GetCurrentTrack()!,
            TestAudioData.WavCut(0.2, 1.0),
            ct);

        var stateA = await cutterA.LoadAsync(ct);
        var stateB = await cutterB.LoadAsync(ct);

        Assert.Empty(stateA.SavedCuts);
        Assert.Single(stateB.SavedCuts);

        // User A cannot delete a cut file belonging to User B's workspace.
        var deleted = await cutterA.DeleteCutAsync(cutB, ct);
        Assert.False(deleted);
        Assert.True(File.Exists(cutB.FullPath));
    }

    [Fact]
    public async Task CutAsync_AllowsShortClipOfLongerTrackWithinQuotaAndFiresStorageChanged()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.7));
        var storageNotifications = 0;
        testWs.UserWorkspace.StorageChanged += () => Interlocked.Increment(ref storageNotifications);

        var source = testWs.AddWaveTrack("source.wav", seconds: 3.0, populateDuration: true);
        var cutter = new CutterService(testWs.UserWorkspace);

        var cut = await cutter.CutAsync(source, TestAudioData.WavCut(0.5, 1.0), ct);

        Assert.True(File.Exists(cut.FullPath));
        Assert.InRange(cut.Duration.TotalSeconds, 0.4, 0.6);
        Assert.True(storageNotifications >= 1);

        var beforeDelete = storageNotifications;
        Assert.True(await cutter.DeleteCutAsync(cut, ct));
        Assert.True(storageNotifications > beforeDelete);
    }

    [Fact]
    public async Task CutAsync_RejectsCutExceedingQuotaWithoutLeavingFileBehind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.30));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5, populateDuration: true);
        var cutter = new CutterService(testWs.UserWorkspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            cutter.CutAsync(source, TestAudioData.WavCut(0.0, 1.0), ct));

        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task LoadAsync_IgnoresUploadedFilesContainingWordCutterInTitle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        testWs.AddWaveTrack("Pizza Cutter.wav", seconds: 1.5, populateDuration: true);
        var cutter = new CutterService(testWs.UserWorkspace);

        var state = await cutter.LoadAsync(ct);

        Assert.NotNull(state.CurrentFile);
        Assert.Empty(state.SavedCuts);
    }

    [Fact]
    public async Task DeleteCutAsync_RemovesCutReferencedInStudioLibraryViaAudioService()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var source = testWs.AddWaveTrack("source.wav", seconds: 2.0, populateDuration: true);
        var cutter = new CutterService(testWs.UserWorkspace);

        var cut = await cutter.CutAsync(source, TestAudioData.WavCut(0.2, 1.0), ct);
        testWs.AudioService.AddTrack(cut.Clone());
        Assert.Equal(2, testWs.AudioService.GetTracks().Count);

        var deleted = await cutter.DeleteCutAsync(cut, ct);

        Assert.True(deleted);
        Assert.False(File.Exists(cut.FullPath));
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Equal(source.Id, testWs.AudioService.GetCurrentTrack()!.Id);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task CutAsync_AllowsCuttingProcessedMp3LongerThanMaxTrackDurationWithinMaxOutputDuration()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o =>
        {
            o.MaxTrackDurationMinutes = 0.03; // 1.8 s
            o.MaxOutputDurationMinutes = 0.10; // 6.0 s
        }));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5, populateDuration: true);

        await testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new SoundChanger.Core.Models.AudioEffectsSettings
            {
                Tempo = 0.5,
                OutputFormat = SoundChanger.Core.Models.AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 128
            },
            ct);

        var processed = testWs.AudioService.GetCurrentTrack()!;
        Assert.True(processed.Duration > testWs.UserWorkspace.Limits.MaxTrackDuration);

        var cutter = new CutterService(testWs.UserWorkspace);
        var cut = await cutter.CutAsync(
            processed,
            TestAudioData.Mp3Cut(0.5, 2.5),
            ct);

        Assert.True(File.Exists(cut.FullPath));
        Assert.InRange(cut.Duration.TotalSeconds, 1.8, 2.2);
    }
}
