using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class StudioViewModelTests
{
    [Fact]
    public void ResetEffects_RestoresEffectDefaultsAndKeepsOutputFormat()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        vm.SetTempo(1.5);
        vm.SetPitch(0.8);
        vm.SetVolume(2.5);
        vm.SetBassGainDb(6.0);
        vm.SetQuality(0.5);
        vm.OutputFormat = AudioOutputFormat.Wav;

        vm.ResetEffects();

        Assert.Equal(1.0, vm.Settings.Tempo);
        Assert.Equal(1.0, vm.Settings.Pitch);
        Assert.Equal(1.0, vm.Settings.Volume);
        Assert.Equal(0.0, vm.Settings.BassGainDb);
        Assert.Equal(1.0, vm.Settings.Quality);
        Assert.Equal(AudioOutputFormat.Wav, vm.Settings.OutputFormat);
    }

    [Fact]
    public void ToggleLivePreview_TogglesState()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        Assert.False(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.True(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.False(vm.IsLivePreviewEnabled);
    }

    [Fact]
    public async Task ApplyEffectsAsync_ResetsLivePreviewEffectsAfterExport()
    {
        using var harness = new StudioTestHarness();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 1.5);
        var vm = harness.ViewModel;
        await vm.InitializeAsync(null);

        vm.SetTempo(1.2);
        vm.SetPitch(0.9);
        vm.SetBassGainDb(4.0);
        vm.OutputFormat = AudioOutputFormat.Wav;

        await vm.ApplyEffectsAsync();

        Assert.Null(vm.OperationError);
        Assert.Equal(1.0, vm.Settings.Tempo);
        Assert.Equal(1.0, vm.Settings.Pitch);
        Assert.Equal(0.0, vm.Settings.BassGainDb);
        Assert.Equal(1.0, vm.Settings.Volume);
        Assert.Equal(1.0, vm.Settings.Quality);
        Assert.Equal(2, vm.SessionTracks.Count);
    }

    [Fact]
    public async Task SearchYoutubeAsync_EmptyQuery_SetsContextualSearchErrorAndClearsOnInput()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        vm.YoutubeSearchQuery = "   ";
        await vm.SearchYoutubeAsync();

        Assert.NotNull(vm.YoutubeSearchError);
        Assert.Null(vm.OperationError);

        vm.YoutubeSearchQuery = "daft punk";
        Assert.Null(vm.YoutubeSearchError);
    }

    [Fact]
    public async Task InitializeAsync_FailedYoutubeDownload_LeavesSearchInputValid()
    {
        using var harness = new StudioTestHarness();
        harness.Downloader.OnDownload = (_, _, _) =>
            throw new SoundChanger.Core.Services.UserFacingException("YouTube download blocked.");
        var vm = harness.ViewModel;

        await vm.InitializeAsync("dQw4w9WgXcQ");
        Assert.Null(vm.YoutubeSearchError);
        Assert.Contains("blocked", vm.OperationError, StringComparison.OrdinalIgnoreCase);

        vm.YoutubeSearchQuery = "ambient";
        Assert.NotNull(vm.OperationError);
        vm.DismissOperationError();
        Assert.Null(vm.OperationError);
    }

    [Fact]
    public async Task MissingTrackVersion_OperationErrorCanBeDismissedWithoutClearingSearchError()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;
        await vm.SearchYoutubeAsync();
        var validation = vm.YoutubeSearchError;
        Assert.NotNull(validation);

        vm.OpenTrackVersion(999);
        Assert.Equal("Could not switch to the selected version.", vm.OperationError);
        Assert.Equal(validation, vm.YoutubeSearchError);

        vm.DismissOperationError();
        Assert.Null(vm.OperationError);
        Assert.Equal(validation, vm.YoutubeSearchError);
    }

    [Fact]
    public async Task OpenTrackVersion_SetsPendingScrollToEditorOnce()
    {
        using var harness = new StudioTestHarness();
        var file = harness.Workspace.AddMetadataTrack("song");
        var vm = harness.ViewModel;
        await vm.InitializeAsync(null);

        Assert.False(vm.ConsumePendingScrollToEditor());

        vm.OpenTrackVersion(file.Id);

        Assert.True(vm.ConsumePendingScrollToEditor());
        Assert.False(vm.ConsumePendingScrollToEditor());
    }

    [Fact]
    public async Task SearchYoutubeAsync_IgnoresConcurrentInvocationsWhileBusy()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<YoutubeVideo>>();
        using var harness = new StudioTestHarness()
            .WithDownloader(d => d.OnSearch = (_, _) => gate.Task);
        var vm = harness.ViewModel;

        vm.YoutubeSearchQuery = "synthwave";

        var first = vm.SearchYoutubeAsync();
        Assert.True(vm.IsBusy);
        Assert.Equal(StudioOperation.SearchingYoutube, vm.ActiveOperation);
        Assert.False(vm.ShowAudioWorkingOverlay);

        await vm.SearchYoutubeAsync();
        Assert.Equal(1, harness.Downloader.SearchCalls);

        gate.SetResult([TestYoutubeData.Video()]);
        await first;

        Assert.False(vm.IsBusy);
        Assert.Single(vm.YoutubeSearchResults!);
    }

    [Fact]
    public async Task InitializeAsync_TracksCurrentTrackAndPreviousNavigationState()
    {
        using var harness = new StudioTestHarness();
        var first = harness.Workspace.AddMetadataTrack("a");
        var second = harness.Workspace.AddMetadataTrack("b");
        var vm = harness.ViewModel;

        await vm.InitializeAsync(null);

        Assert.True(vm.IsCurrentTrack(second.Id));
        Assert.False(vm.IsCurrentTrack(first.Id));
        Assert.True(vm.CanRevertToPreviousVersion);

        vm.RevertToPreviousVersion();

        Assert.True(vm.IsCurrentTrack(first.Id));
        Assert.False(vm.CanRevertToPreviousVersion);
    }

    [Fact]
    public async Task SearchYoutubeAsync_ShowsInlineErrorWhenRateLimited()
    {
        using var harness = new StudioTestHarness()
            .WithRateLimit(o =>
            {
                o.Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 };
                o.GuestSearch = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 };
            });
        var vm = harness.ViewModel;

        vm.YoutubeSearchQuery = "synthwave";
        await vm.SearchYoutubeAsync();
        Assert.Null(vm.YoutubeSearchError);

        await vm.SearchYoutubeAsync();

        Assert.Equal(1, harness.Downloader.SearchCalls);
        Assert.StartsWith("Too many requests", vm.YoutubeSearchError, StringComparison.Ordinal);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task LoadYoutubeTrackAsync_DoesNotConsumeDownloadPermitWhenTrackAlreadyLoaded()
    {
        using var harness = new StudioTestHarness()
            .WithRateLimit(o => o.Download = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.Workspace.AddWaveTrack("cached.wav", seconds: 0.5, videoId: "dQw4w9WgXcQ");
        harness.ExhaustRateLimit(RateLimitedAction.Download);

        await harness.ViewModel.LoadYoutubeTrackAsync("dQw4w9WgXcQ");

        Assert.Null(harness.ViewModel.YoutubeSearchError);
        Assert.True(harness.ViewModel.PendingScrollToEditor);
    }

    [Fact]
    public async Task SearchYoutubeAsync_DoesNotLeakRawInvalidOperationExceptionMessages()
    {
        using var harness = new StudioTestHarness()
            .WithDownloader(d => d.OnSearch = (_, _) => Task.FromException<IReadOnlyList<YoutubeVideo>>(
                new InvalidOperationException("YouTube is not configured. Set YoutubeApiSettings:ApiKey.")));
        var vm = harness.ViewModel;

        vm.YoutubeSearchQuery = "synthwave";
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

        vm.YoutubeSearchQuery = "ambient";
        var searchTask = vm.SearchYoutubeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        vm.Dispose();
        await searchTask;

        Assert.True(wasCanceled);
        Assert.Null(vm.YoutubeSearchError);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void PreviewClampHints_ShowOnlyWhenLivePreviewEnabledAndBelowMinimum()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        vm.SetTempo(0.15);
        vm.SetPitch(0.20);
        Assert.False(vm.ShowTempoPreviewClampHint);
        Assert.False(vm.ShowPitchPreviewClampHint);

        vm.ToggleLivePreview();
        Assert.True(vm.ShowTempoPreviewClampHint);
        Assert.True(vm.ShowPitchPreviewClampHint);

        vm.ToggleLivePreview();
        Assert.False(vm.ShowTempoPreviewClampHint);
        Assert.False(vm.ShowPitchPreviewClampHint);
    }

    [Fact]
    public async Task UploadSelectedFileAsync_InvokesHttpUploadHelperAndReportsError()
    {
        using var harness = new StudioTestHarness();
        harness.JsRuntime.OnInvoke = (id, _) =>
            id == "soundChanger.uploadSelectedFile"
                ? new StudioViewModel.UploadResult("error", null, "File type rejected.")
                : null;
        var vm = harness.ViewModel;

        await vm.UploadSelectedFileAsync();

        #pragma warning disable BL0016
        Assert.Equal(1, harness.JsRuntime.CountCalls("soundChanger.uploadSelectedFile"));
        #pragma warning restore BL0016
        Assert.Equal("File type rejected.", vm.OperationError);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task UploadSelectedFileAsync_ReportsFallbackErrorOnInteropNull_AndIgnoresEmptyOrAborted()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        // JS interop failure returns null -> fallback error shown inline.
        harness.JsRuntime.OnInvoke = (_, _) => null;
        await vm.UploadSelectedFileAsync();
        Assert.Equal("Could not upload the selected file. Please try again.", vm.OperationError);

        // Empty and aborted results clear error without showing one.
        harness.JsRuntime.OnInvoke = (_, _) => new StudioViewModel.UploadResult("empty", null, null);
        await vm.UploadSelectedFileAsync();
        Assert.Null(vm.OperationError);

        harness.JsRuntime.OnInvoke = (_, _) => new StudioViewModel.UploadResult("aborted", null, null);
        await vm.UploadSelectedFileAsync();
        Assert.Null(vm.OperationError);
    }

    [Fact]
    public async Task UploadSelectedFileAsync_OnSuccess_SelectsUploadedTrackAndQueuesScroll()
    {
        using var harness = new StudioTestHarness();
        var track = harness.Workspace.AddWaveTrack("uploaded.wav", seconds: 0.5);
        harness.JsRuntime.OnInvoke = (id, _) =>
            id == "soundChanger.uploadSelectedFile"
                ? new StudioViewModel.UploadResult("ok", track.Id, null)
                : null;
        var vm = harness.ViewModel;

        await vm.UploadSelectedFileAsync();

        Assert.Null(vm.OperationError);
        Assert.Equal(track.Id, vm.CurrentTrack?.Id);
        Assert.True(vm.PendingScrollToEditor);
    }

    [Fact]
    public async Task InitializeAsync_WithTrackId_ReplacesHistoryEntryWithRoot()
    {
        using var harness = new StudioTestHarness();
        var track = harness.Workspace.AddWaveTrack("cut.wav", seconds: 0.5);

        var handled = await harness.ViewModel.InitializeAsync(null, track.Id);

        Assert.True(handled);
        Assert.Equal(track.Id, harness.ViewModel.CurrentTrack?.Id);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
        Assert.True(harness.Navigation.LastReplace);
        Assert.False(harness.Navigation.LastForceLoad);
    }

    [Fact]
    public async Task InitializeAsync_WithExistingVideoId_ReplacesHistoryEntryWithRoot()
    {
        using var harness = new StudioTestHarness();
        var track = harness.Workspace.AddWaveTrack("cached.wav", seconds: 0.5, videoId: "dQw4w9WgXcQ");

        var handled = await harness.ViewModel.InitializeAsync("dQw4w9WgXcQ");

        Assert.True(handled);
        Assert.Equal(track.Id, harness.ViewModel.CurrentTrack?.Id);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
        Assert.True(harness.Navigation.LastReplace);
        Assert.False(harness.Navigation.LastForceLoad);
    }

    [Fact]
    public async Task InitializeAsync_WhenBusyAndTrackNotLoaded_SetsErrorWithoutClearingNavigation()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<YoutubeVideo>>();
        using var harness = new StudioTestHarness()
            .WithDownloader(d => d.OnSearch = (_, _) => gate.Task);
        var vm = harness.ViewModel;
        vm.YoutubeSearchQuery = "ambient";

        var searchTask = vm.SearchYoutubeAsync();
        Assert.True(vm.IsBusy);

        var handled = await vm.InitializeAsync("dQw4w9WgXcQ");

        Assert.False(handled);
        Assert.Null(harness.Navigation.LastNavigatedUri);
        Assert.Equal(SoundChanger.Core.Services.UserFacingException.WorkspaceBusyMessage, vm.OperationError);
        Assert.Null(vm.YoutubeSearchError);

        gate.SetResult([]);
        await searchTask;
    }

    [Fact]
    public async Task InitializeAsync_RequireConfirmation_DoesNotDownload_SetsPending()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        var initialized = await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);

        Assert.True(initialized);
        Assert.Equal("dQw4w9WgXcQ", vm.PendingDeepLinkVideoId);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Null(harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task ConfirmDeepLink_Downloads()
    {
        using var harness = new StudioTestHarness();
        var downloadedPath = SoundChanger.Tests.Testing.Audio.AudioTestFiles.WriteWave(
            harness.Workspace.RootPath,
            "deep-link.wav",
            seconds: 0.5);
        harness.Downloader.WithDownloadResult(
            new YoutubeVideo { Id = "dQw4w9WgXcQ", Title = "Confirmed Track" },
            downloadedPath);
        var vm = harness.ViewModel;

        await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);
        Assert.Equal("dQw4w9WgXcQ", vm.PendingDeepLinkVideoId);

        await vm.ConfirmDeepLinkAsync();

        Assert.Null(vm.PendingDeepLinkVideoId);
        Assert.Equal(1, harness.Downloader.DownloadCalls);
        Assert.NotNull(vm.CurrentTrack);
        Assert.Equal("dQw4w9WgXcQ", vm.CurrentTrack.VideoId);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task ExistingTrack_NoConfirmationNeeded()
    {
        using var harness = new StudioTestHarness();
        var existing = harness.Workspace.AddWaveTrack("existing.wav", seconds: 0.5);
        var withVideoId = existing with { VideoId = "dQw4w9WgXcQ" };
        harness.Workspace.AudioService.DeleteTrack(existing.Id);
        var added = harness.Workspace.AudioService.AddTrack(withVideoId);
        var vm = harness.ViewModel;

        await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);

        Assert.Null(vm.PendingDeepLinkVideoId);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Equal(added.Id, vm.CurrentTrack?.Id);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task DismissDeepLink_ClearsPendingAndNavigatesHome()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;

        await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);
        vm.DismissDeepLink();

        Assert.Null(vm.PendingDeepLinkVideoId);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task SearchYoutubeAsync_ResolvesDirectVideoUrlViaGetVideoWithoutCallingSearch()
    {
        using var harness = new StudioTestHarness();
        harness.Downloader.VideoResult = new YoutubeVideo
        {
            Id = "dQw4w9WgXcQ",
            Title = "Direct Video",
            Url = YoutubeIds.VideoUrl("dQw4w9WgXcQ")
        };

        var vm = harness.ViewModel;
        vm.YoutubeSearchQuery = "https://youtu.be/dQw4w9WgXcQ?si=" + new string('x', 180);
        await vm.SearchYoutubeAsync();

        Assert.Null(vm.YoutubeSearchError);
        Assert.Equal(1, harness.Downloader.GetVideoCalls);
        Assert.Equal(0, harness.Downloader.SearchCalls);
        Assert.Equal("dQw4w9WgXcQ", harness.Downloader.LastVideoId);
        var result = Assert.Single(vm.YoutubeSearchResults!);
        Assert.Equal("Direct Video", result.Title);
    }

    [Fact]
    public async Task SearchYoutubeAsync_RejectsOverlongFreeTextQuery()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;
        vm.YoutubeSearchQuery = new string('a', YoutubeApiOptions.MaxSearchQueryLength + 1);

        await vm.SearchYoutubeAsync();

        Assert.NotNull(vm.YoutubeSearchError);
        Assert.Contains("too long", vm.YoutubeSearchError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, harness.Downloader.SearchCalls);
        Assert.Equal(0, harness.Downloader.GetVideoCalls);
    }

    [Fact]
    public async Task DownloadTrackAsync_RateLimitsProcessActionWhenWavRequiresConversion()
    {
        using var harness = new StudioTestHarness()
            .WithRateLimit(o => o.Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        var first = harness.Workspace.AddWaveTrack("one.wav", seconds: 0.5);
        var second = harness.Workspace.AddWaveTrack("two.wav", seconds: 0.5);
        harness.ExhaustRateLimit(RateLimitedAction.Process);

        Assert.True(harness.Workspace.AudioService.NeedsMp3Conversion(first.Id));
        Assert.True(harness.Workspace.AudioService.NeedsMp3Conversion(second.Id));

        await harness.ViewModel.DownloadTrackAsync(second.Id);

        Assert.NotNull(harness.ViewModel.OperationError);
        Assert.StartsWith("Too many requests", harness.ViewModel.OperationError, StringComparison.Ordinal);
        Assert.Equal(0, harness.JsRuntime.DownloadCalls);
        Assert.False(harness.ViewModel.IsDownloading);
    }

    [Fact]
    public async Task DownloadTrackAsync_SkipsProcessRateLimitWhenFileIsAlreadyMp3()
    {
        using var harness = new StudioTestHarness()
            .WithRateLimit(o => o.Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        var track = harness.Workspace.AddMp3StubTrack("ready.mp3");
        harness.ExhaustRateLimit(RateLimitedAction.Process);

        Assert.False(harness.Workspace.AudioService.NeedsMp3Conversion(track.Id));

        await harness.ViewModel.DownloadTrackAsync(track.Id);

        Assert.Null(harness.ViewModel.OperationError);
        Assert.Equal(1, harness.JsRuntime.DownloadCalls);
    }

    [Fact]
    public async Task Dispose_BeforeOrDuringAsyncOperation_ExitsCleanlyWithoutError()
    {
        using var harness = new StudioTestHarness();
        var vm = harness.ViewModel;
        vm.Dispose();

        vm.YoutubeSearchQuery = "test query";
        await vm.SearchYoutubeAsync();
        await vm.LoadYoutubeTrackAsync("dQw4w9WgXcQ");
        await vm.DownloadTrackAsync();

        Assert.Null(vm.YoutubeSearchError);
        Assert.Null(vm.OperationError);
        Assert.Equal(0, harness.Downloader.SearchCalls);
    }
}
