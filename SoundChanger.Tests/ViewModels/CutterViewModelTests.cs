using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class CutterViewModelTests
{
    [Fact]
    public async Task InitializeAsync_WithNoLoadedTrack_SetsLoadError()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<CutterViewModel>();

        await vm.InitializeAsync();

        Assert.False(vm.IsReady);
        Assert.NotNull(vm.LoadError);
        Assert.Null(vm.ActionError);
    }

    [Fact]
    public async Task InitializeAsync_IgnoresUploadedFilesContainingWordCutterInTitle()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("Pizza Cutter.wav", seconds: 1.5, populateDuration: true);
        var vm = harness.Create<CutterViewModel>();

        await vm.InitializeAsync();

        Assert.True(vm.IsReady);
        Assert.NotNull(vm.CurrentFile);
        Assert.Empty(vm.SavedCuts);
    }

    [Fact]
    public async Task CutAsync_WithInvalidRange_SetsActionErrorAndKeepsCutterReady()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("song.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();

        await vm.InitializeAsync();
        Assert.True(vm.IsReady);

        await vm.CutAsync(startSeconds: 5, endSeconds: 2);

        Assert.True(vm.IsReady);
        Assert.Null(vm.LoadError);
        Assert.NotNull(vm.ActionError);

        vm.DismissActionError();
        Assert.Null(vm.ActionError);
    }

    [Fact]
    public async Task CutAsync_KeepSelection_CreatesCutAndPrependsToList()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("track.wav", seconds: 3.0);
        var vm = harness.Create<CutterViewModel>();
        var ct = TestContext.Current.CancellationToken;

        await vm.InitializeAsync();
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        vm.SetFadeIn(0.1);
        vm.SetFadeOut(0.1);

        await vm.CutAsync(0.5, 2.0);
        await WaitForLastJobAsync(vm, ct);

        Assert.Null(vm.ActionError);
        Assert.NotNull(vm.StatusMessage);
        Assert.Single(vm.SavedCuts);
        Assert.Equal(vm.SavedCuts[0].Id, vm.NewestCutId);
        Assert.True(File.Exists(vm.SavedCuts[0].FullPath));
        Assert.InRange(vm.SavedCuts[0].Duration.TotalSeconds, 1.45, 1.55);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_WithCrossfade_StitchesAudio()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("track.wav", seconds: 3.0);
        var vm = harness.Create<CutterViewModel>();
        var ct = TestContext.Current.CancellationToken;

        await vm.InitializeAsync();
        vm.SetMode(AudioCutMode.RemoveSelection);
        vm.SetCrossfade(0.2);
        vm.SetOutputFormat(AudioOutputFormat.Wav);

        await vm.CutAsync(1.0, 2.0);
        await WaitForLastJobAsync(vm, ct);

        Assert.Null(vm.ActionError);
        Assert.Single(vm.SavedCuts);
        Assert.Contains("Cut Out", vm.SavedCuts[0].Title);
        Assert.InRange(vm.SavedCuts[0].Duration.TotalSeconds, 1.75, 1.85);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_EntireTrack_SetsActionError()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("track.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();

        await vm.InitializeAsync();
        vm.SetMode(AudioCutMode.RemoveSelection);

        await vm.CutAsync(0.0, 2.0);

        Assert.NotNull(vm.ActionError);
        Assert.Empty(vm.SavedCuts);
    }

    [Fact]
    public void SwitchingToM4a_ClampsThePreviousBitrate()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<CutterViewModel>();
        vm.SetMp3BitrateKbps(320);
        vm.SetOutputFormat(AudioOutputFormat.M4a);

        Assert.Equal(256, vm.Mp3BitrateKbps);
        Assert.DoesNotContain(320, AudioRanges.SupportedBitratesKbps(vm.OutputFormat));
        Assert.Contains(320, AudioRanges.SupportedBitratesKbps(AudioOutputFormat.Mp3));
    }

    [Theory]
    [InlineData(AudioOutputFormat.Mp3, true)]
    [InlineData(AudioOutputFormat.Opus, true)]
    [InlineData(AudioOutputFormat.M4a, true)]
    [InlineData(AudioOutputFormat.Wav, false)]
    [InlineData(AudioOutputFormat.Flac, false)]
    public void ShowBitrate_OnlyEnabledForLossyFormats(AudioOutputFormat format, bool expected)
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<CutterViewModel>();

        vm.SetOutputFormat(format);

        Assert.Equal(expected, vm.ShowBitrate);
    }

    [Fact]
    public async Task LoadCutAsSourceAndDelete_ProtectsActiveSourceAndAllowsDeletingOthers()
    {
        using var harness = new TestServiceContainer();
        var original = harness.Workspace.AddWaveTrack("source.wav", seconds: 3.0);
        var vm = harness.Create<CutterViewModel>();
        var ct = TestContext.Current.CancellationToken;

        await vm.InitializeAsync();
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        await vm.CutAsync(0.5, 2.0);
        await WaitForLastJobAsync(vm, ct);

        var cutFile = vm.SavedCuts[0];
        var loaded = await vm.LoadCutAsSourceAsync(cutFile.Id);

        Assert.True(loaded);
        Assert.Equal(cutFile.FullPath, vm.CurrentFile!.FullPath);

        // Deleting the active source is blocked.
        vm.DeleteCut(cutFile.Id);
        Assert.NotNull(vm.ActionError);
        Assert.True(File.Exists(cutFile.FullPath));

        // Switching back to original allows deleting the cut cleanly from the single library.
        var switched = await vm.SelectTrackAsync(original.Id);
        Assert.True(switched);
        vm.DeleteCut(cutFile.Id);
        Assert.Null(vm.ActionError);
        Assert.Empty(vm.SavedCuts);
        Assert.Single(harness.Workspace.AudioService.GetTracks());
        Assert.False(File.Exists(cutFile.FullPath));

        // OpenCutInStudio does not navigate when the cut is missing.
        vm.OpenCutInStudio(9999);
        Assert.NotNull(vm.ActionError);
        Assert.Null(harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task OpenCutInStudio_NavigatesWithTrackIdWithoutDuplicatingLibraryEntry()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();
        var ct = TestContext.Current.CancellationToken;

        await vm.InitializeAsync();
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        await vm.CutAsync(0.2, 1.2);
        await WaitForLastJobAsync(vm, ct);

        var cutId = vm.SavedCuts[0].Id;
        vm.OpenCutInStudio(cutId);
        vm.OpenCutInStudio(cutId);

        Assert.Equal($"/?trackId={cutId}", harness.Navigation.LastNavigatedUri);
        Assert.False(harness.Navigation.LastForceLoad);
        Assert.Equal(2, harness.Workspace.AudioService.GetTracks().Count);
    }

    [Fact]
    public async Task SelectTrackAsync_InCutterDoesNotMutateStudioCurrentTrackInAnotherTab()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav", seconds: 2.0);
        var second = harness.Workspace.AddWaveTrack("second.wav", seconds: 2.0);
        var studioVm = harness.Create<SoundChangerBlazorServer.ViewModels.StudioViewModel>();
        var cutterVm = harness.Create<SoundChangerBlazorServer.ViewModels.CutterViewModel>();

        await studioVm.InitializeAsync(null);
        await cutterVm.InitializeAsync();

        Assert.Equal(second.Id, studioVm.CurrentTrack!.Id);
        Assert.Equal(second.Id, cutterVm.CurrentFile!.Id);

        Assert.True(await cutterVm.SelectTrackAsync(first.Id));
        Assert.Equal(first.Id, cutterVm.CurrentFile!.Id);
        Assert.Equal(second.Id, studioVm.CurrentTrack!.Id);
    }

    [Fact]
    public async Task SelectTrackAsync_AndOpenCutInStudio_HandleDeletedTracksWithoutThrowing()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav", seconds: 2.0);
        harness.Workspace.AddWaveTrack("second.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();
        var ct = TestContext.Current.CancellationToken;

        await vm.InitializeAsync();
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        await vm.CutAsync(0.2, 1.0);
        await WaitForLastJobAsync(vm, ct);
        var cut = vm.SavedCuts[0];

        // Delete track from another tab before selecting it in Cutter.
        harness.Workspace.AudioService.DeleteTrack(first.Id);
        var selected = await vm.SelectTrackAsync(first.Id);
        Assert.False(selected);
        Assert.NotNull(vm.ActionError);

        // Delete the cut file on disk before opening in Studio.
        File.Delete(cut.FullPath);
        vm.OpenCutInStudio(cut.Id);
        Assert.NotNull(vm.ActionError);
        Assert.Null(harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task SelectTrack_AfterRemovedTrack_ClearsLoadError()
    {
        using var harness = new TestServiceContainer();
        var source = harness.Workspace.AddWaveTrack("source.wav");
        var vm = harness.Create<CutterViewModel>();
        await vm.InitializeAsync(source.Id);

        harness.Workspace.AudioService.DeleteTrack(source.Id);
        vm.SyncFromLibrary();
        Assert.NotNull(vm.LoadError);

        var clip = harness.Workspace.AddWaveTrack("clip.wav");
        Assert.True(await vm.SelectTrackAsync(clip.Id));
        Assert.Null(vm.LoadError);
        Assert.True(vm.IsReady);
        Assert.Equal(clip.Id, vm.CurrentFile?.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectTrack_SlowEarlierSelection_DoesNotOverwriteLater(bool probeSucceeded)
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav", populateDuration: false);
        var clip = harness.Workspace.AddWaveTrack("clip.wav", seconds: 10, populateDuration: true);
        var vm = harness.Create<CutterViewModel>();
        var (probe, earlier) = StartSlowSelection(vm, first);
        Assert.False(earlier.IsCompleted);
        Assert.True(await vm.LoadCutAsSourceAsync(clip.Id));
        vm.SyncRangeFromTimeline(2, 5);
        probe.SetResult(probeSucceeded ? first : null);

        Assert.False(await earlier);
        Assert.Equal(clip.Id, vm.CurrentFile?.Id);
        Assert.Equal(2, vm.StartSeconds);
        Assert.Equal(5, vm.EndSeconds);
        Assert.Contains(clip.Title, vm.StatusMessage);
        Assert.Null(vm.ActionError);
    }

    [Fact]
    public async Task SelectTrack_MissingLaterTrack_PreservesItsErrorWhenEarlierProbeCompletes()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav");
        var vm = harness.Create<CutterViewModel>();
        var (probe, earlier) = StartSlowSelection(vm, first);
        Assert.False(await vm.SelectTrackAsync(9999));
        var error = vm.ActionError;
        Assert.NotNull(error);
        probe.SetResult(first);

        Assert.False(await earlier);
        Assert.Equal(error, vm.ActionError);
        Assert.Null(vm.CurrentFile);
    }

    [Fact]
    public async Task SelectTrack_ReturnToCurrentTrack_SupersedesPendingSelectionAndKeepsRange()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav");
        var current = harness.Workspace.AddWaveTrack("current.wav", seconds: 10, populateDuration: true);
        var vm = harness.Create<CutterViewModel>();
        await vm.InitializeAsync(current.Id);
        vm.SyncRangeFromTimeline(2, 5);

        var (probe, earlier) = StartSlowSelection(vm, first);
        await vm.SelectTrackAsync(current.Id);
        probe.SetResult(first);

        Assert.False(await earlier);
        Assert.Equal(current.Id, vm.CurrentFile?.Id);
        Assert.Equal(2, vm.StartSeconds);
        Assert.Equal(5, vm.EndSeconds);
    }

    [Fact]
    public async Task SyncFromLibrary_ClearsCurrentFileAndSetsLoadErrorWhenActiveTrackDeletedExternally()
    {
        using var harness = new TestServiceContainer();
        var source = harness.Workspace.AddWaveTrack("source.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();
        var stateNotifications = 0;
        vm.StateChanged += () => Interlocked.Increment(ref stateNotifications);

        await vm.InitializeAsync();
        Assert.True(vm.IsReady);

        // External deletion raises StateChanged without mutating ViewModel off-thread;
        // SyncFromLibrary on the UI dispatcher clears CurrentFile and sets LoadError.
        harness.Workspace.AudioService.DeleteTrack(source.Id);
        Assert.Equal(1, stateNotifications);
        Assert.NotNull(vm.CurrentFile);

        vm.SyncFromLibrary();

        Assert.Null(vm.CurrentFile);
        Assert.False(vm.IsReady);
        Assert.NotNull(vm.LoadError);
    }

    [Fact]
    public async Task ReportWaveformUnavailable_SetsErrorForCurrentTrack_AndResetsOnTrackSwitchOrInit()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav", seconds: 2.0);
        harness.Workspace.AddWaveTrack("second.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();

        await vm.InitializeAsync();

        // Null or empty audioUrl is rejected by the stale-track guard.
        Assert.False(vm.ReportWaveformUnavailable(null));
        Assert.False(vm.ReportWaveformUnavailable(string.Empty));
        Assert.Null(vm.ActionError);

        Assert.True(vm.ReportWaveformUnavailable(vm.CurrentFile!.AudioUrl));
        Assert.NotNull(vm.ActionError);

        Assert.True(await vm.SelectTrackAsync(first.Id));
        Assert.Null(vm.ActionError);

        // Stale-track guard ignores a failure callback for a previously loaded track.
        var secondUrl = harness.Workspace.AudioService.GetTracks().Last(t => t.Id != first.Id).AudioUrl;
        Assert.False(vm.ReportWaveformUnavailable(secondUrl));
        Assert.Null(vm.ActionError);

        Assert.True(vm.ReportWaveformUnavailable(first.AudioUrl));
        Assert.NotNull(vm.ActionError);

        await vm.InitializeAsync();
        Assert.Null(vm.ActionError);
    }

    [Fact]
    public async Task SyncRangeFromTimeline_ClampsToDurationAndMinSelection()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("ten-seconds.wav", seconds: 10.0, populateDuration: true);
        var vm = harness.Create<CutterViewModel>();

        await vm.InitializeAsync();

        vm.SyncRangeFromTimeline(-1, 20);
        Assert.Equal(0, vm.StartSeconds);
        Assert.Equal(10, vm.EndSeconds);

        vm.SyncRangeFromTimeline(9.97, 9.98);
        Assert.Equal(9.9, vm.StartSeconds, precision: 6);
        Assert.Equal(10, vm.EndSeconds, precision: 6);

        vm.SyncRangeFromTimeline(double.NaN, 5);
        Assert.Equal(9.9, vm.StartSeconds, precision: 6);
        Assert.Equal(10, vm.EndSeconds, precision: 6);
    }

    [Fact]
    public void SetFade_RoundsAndClamps()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<CutterViewModel>();

        vm.SetFadeIn(99);
        Assert.Equal(AudioRanges.MaxFadeSeconds, vm.FadeInSeconds);

        vm.SetFadeOut(-5);
        Assert.Equal(0, vm.FadeOutSeconds);

        vm.SetCrossfade(0.123);
        Assert.Equal(0.12, vm.CrossfadeSeconds);

        vm.SetFadeIn(double.NaN);
        Assert.Equal(AudioRanges.MaxFadeSeconds, vm.FadeInSeconds);
    }

    [Fact]
    public async Task CutAsync_SurvivesViewModelDisposalAndSavesCutToWorkspace()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 2.0);
        var vm = harness.Create<CutterViewModel>();
        var ct = TestContext.Current.CancellationToken;

        await vm.InitializeAsync();
        vm.SetOutputFormat(AudioOutputFormat.Wav);

        await vm.CutAsync(0.2, 1.2);
        Assert.NotNull(vm.LastSubmittedJob);
        var handle = vm.LastSubmittedJob!;

        // Simulate navigating away from Cutter immediately after clicking Trim & save.
        vm.Dispose();

        var completed = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(SoundChanger.Core.Jobs.AudioJobStatus.Completed, completed.Status);
        Assert.Single(harness.Workspace.AudioService.GetTracks(AudioFileKind.Cut));
    }

    [Fact]
    public async Task Dispose_DuringInitialize_LeavesNoError()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 1.0, populateDuration: false);
        var vm = harness.Create<CutterViewModel>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.EnsureDurationFunc = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        };

        var initTask = vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(initTask.IsCompleted);

        vm.Dispose();
        await initTask;

        Assert.Null(vm.LoadError);
        Assert.Null(vm.ActionError);
        Assert.Null(vm.CurrentFile);
    }

    private static (TaskCompletionSource<AudioFile?> Probe, Task<bool> Selection) StartSlowSelection(
        CutterViewModel vm, AudioFile first)
    {
        var probe = new TaskCompletionSource<AudioFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.EnsureDurationFunc = (track, _) => track.Id == first.Id ? probe.Task : Task.FromResult<AudioFile?>(track);
        return (probe, vm.SelectTrackAsync(first.Id));
    }

    private static async Task WaitForLastJobAsync(
        SoundChangerBlazorServer.ViewModels.CutterViewModel vm,
        CancellationToken ct)
    {
        Assert.NotNull(vm.LastSubmittedJob);
        await vm.LastSubmittedJob!.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SyncFromLibrary();
    }
}
