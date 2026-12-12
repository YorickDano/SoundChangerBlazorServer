using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class HomeViewModelTests
{
    [Fact]
    public void ResetSettings_RestoresEffectDefaultsAndKeepsOutputFormat()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        vm.SetTempo(1.5);
        vm.SetPitch(0.8);
        vm.SetVolume(2.5);
        vm.SetBass(1.6);
        vm.SetQuality(0.5);
        vm.Settings.OutputFormat = AudioOutputFormat.Wav;

        vm.ResetSettings();

        Assert.Equal(1.0, vm.Settings.Tempo);
        Assert.Equal(1.0, vm.Settings.Pitch);
        Assert.Equal(1.0, vm.Settings.Volume);
        Assert.Equal(1.0, vm.Settings.Bass);
        Assert.Equal(1.0, vm.Settings.Quality);
        Assert.Equal(AudioOutputFormat.Wav, vm.Settings.OutputFormat);
    }

    [Fact]
    public void ToggleLivePreview_TogglesState()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        Assert.True(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.False(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.True(vm.IsLivePreviewEnabled);
    }

    [Fact]
    public async Task ChangeSoundAsync_ResetsLivePreviewEffectsAfterExport()
    {
        using var harness = new StudioTestHarness();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 1.5);
        var vm = harness.ViewModel;
        await vm.InitializeAsync(null);

        vm.SetTempo(1.2);
        vm.SetPitch(0.9);
        vm.SetBass(1.4);
        vm.Settings.OutputFormat = AudioOutputFormat.Wav;

        await vm.ChangeSoundAsync();

        Assert.Null(vm.EffectsError);
        Assert.Equal(1.0, vm.Settings.Tempo);
        Assert.Equal(1.0, vm.Settings.Pitch);
        Assert.Equal(1.0, vm.Settings.Bass);
        Assert.Equal(1.0, vm.Settings.Volume);
        Assert.Equal(1.0, vm.Settings.Quality);
        Assert.Equal(2, vm.AudioFiles.Count);
    }

    [Fact]
    public async Task SearchYoutubeAsync_EmptyQuery_SetsContextualSearchErrorAndClearsOnInput()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        vm.YoutubeSearch = "   ";
        await vm.SearchYoutubeAsync();

        Assert.NotNull(vm.YoutubeSearchError);
        Assert.Null(vm.UploadError);
        Assert.Null(vm.EffectsError);

        vm.YoutubeSearch = "daft punk";
        Assert.Null(vm.YoutubeSearchError);
    }

    [Fact]
    public async Task ReturnTo_SetsPendingScrollToEditorOnce()
    {
        using var harness = new StudioTestHarness();
        var file = harness.Workspace.AddMetadataTrack("song");
        var vm = harness.ViewModel;
        await vm.InitializeAsync(null);

        Assert.False(vm.ConsumePendingScrollToEditor());

        vm.ReturnTo(file.Id);

        Assert.True(vm.ConsumePendingScrollToEditor());
        Assert.False(vm.ConsumePendingScrollToEditor());
    }

    [Fact]
    public async Task SearchYoutubeAsync_IgnoresConcurrentInvocationsWhileLoading()
    {
        var gate = new TaskCompletionSource<IEnumerable<YoutubeVideo>>();
        using var harness = new StudioTestHarness()
            .WithDownloader(d => d.OnSearch = (_, _) => gate.Task);
        var vm = harness.ViewModel;

        vm.YoutubeSearch = "synthwave";

        var first = vm.SearchYoutubeAsync();
        Assert.True(vm.IsLoading);

        await vm.SearchYoutubeAsync();
        Assert.Equal(1, harness.Downloader.SearchCalls);

        gate.SetResult([YoutubeDataBuilder.Video()]);
        await first;

        Assert.False(vm.IsLoading);
        Assert.Single(vm.Videos!);
    }

    [Fact]
    public async Task InitializeAsync_TracksCurrentFileAndPreviousNavigationState()
    {
        using var harness = new StudioTestHarness();
        var first = harness.Workspace.AddMetadataTrack("a");
        var second = harness.Workspace.AddMetadataTrack("b");
        var vm = harness.ViewModel;

        await vm.InitializeAsync(null);

        Assert.True(vm.IsCurrentFile(second.Id));
        Assert.False(vm.IsCurrentFile(first.Id));
        Assert.True(vm.CanReturnToPrevious);

        vm.ReturnToPrevious();

        Assert.True(vm.IsCurrentFile(first.Id));
        Assert.False(vm.CanReturnToPrevious);
    }

    [Fact]
    public async Task SearchYoutubeAsync_ShowsInlineErrorWhenRateLimited()
    {
        using var harness = new StudioTestHarness()
            .WithRateLimit(o => o.Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        var vm = harness.ViewModel;

        vm.YoutubeSearch = "synthwave";
        await vm.SearchYoutubeAsync();
        Assert.Null(vm.YoutubeSearchError);

        await vm.SearchYoutubeAsync();

        Assert.Equal(1, harness.Downloader.SearchCalls);
        Assert.StartsWith("Too many requests", vm.YoutubeSearchError, StringComparison.Ordinal);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task ModifyVideoAsync_DoesNotConsumeDownloadPermitWhenTrackAlreadyLoaded()
    {
        using var harness = new StudioTestHarness()
            .WithRateLimit(o => o.Download = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.Workspace.AddWaveTrack("cached.wav", seconds: 0.5, videoId: "dQw4w9WgXcQ");
        harness.ExhaustRateLimit(RateLimitedAction.Download);

        await harness.ViewModel.ModifyVideoAsync("dQw4w9WgXcQ");

        Assert.Null(harness.ViewModel.YoutubeSearchError);
        Assert.True(harness.ViewModel.PendingScrollToEditor);
    }

    [Fact]
    public async Task SearchYoutubeAsync_DoesNotLeakRawInvalidOperationExceptionMessages()
    {
        using var harness = new StudioTestHarness()
            .WithDownloader(d => d.OnSearch = (_, _) => Task.FromException<IEnumerable<YoutubeVideo>>(
                new InvalidOperationException("YouTube is not configured. Set YoutubeApiSettings:ApiKey.")));
        var vm = harness.ViewModel;

        vm.YoutubeSearch = "synthwave";
        await vm.SearchYoutubeAsync();

        Assert.NotNull(vm.YoutubeSearchError);
        Assert.DoesNotContain("YoutubeApiSettings", vm.YoutubeSearchError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ApiKey", vm.YoutubeSearchError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("(ref:", vm.YoutubeSearchError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose_CancelsInFlightSearchWithoutSettingError()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wasCanceled = false;

        using var harness = new StudioTestHarness()
            .WithDownloader(d => d.OnSearch = async (_, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return [];
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    wasCanceled = true;
                    throw;
                }
            });
        var vm = harness.ViewModel;

        vm.YoutubeSearch = "ambient";
        var searchTask = vm.SearchYoutubeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        vm.Dispose();
        await searchTask;

        Assert.True(wasCanceled);
        Assert.Null(vm.YoutubeSearchError);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public void PreviewClampHints_ShowOnlyWhenLivePreviewEnabledAndBelowMinimum()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        Assert.False(vm.ShowTempoPreviewClampHint);
        Assert.False(vm.ShowPitchPreviewClampHint);

        vm.SetTempo(0.15);
        vm.SetPitch(0.20);
        Assert.True(vm.ShowTempoPreviewClampHint);
        Assert.True(vm.ShowPitchPreviewClampHint);

        vm.ToggleLivePreview();
        Assert.False(vm.ShowTempoPreviewClampHint);
        Assert.False(vm.ShowPitchPreviewClampHint);
    }
}
