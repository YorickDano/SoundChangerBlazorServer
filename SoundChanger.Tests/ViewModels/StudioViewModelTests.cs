using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class StudioViewModelTests
{
    [Fact]
    public void ResetEffects_RestoresEffectDefaultsAndKeepsOutputFormat()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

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
    public void SwitchingToM4a_ClampsThePreviousBitrate()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();
        vm.Mp3BitrateKbps = 320;
        vm.OutputFormat = AudioOutputFormat.M4a;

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
        var vm = harness.Create<StudioViewModel>();

        vm.OutputFormat = format;

        Assert.Equal(expected, vm.ShowBitrate);
    }

    [Fact]
    public void ToggleLivePreview_TogglesState()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        Assert.False(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.True(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.False(vm.IsLivePreviewEnabled);
    }

    [Fact]
    public async Task ApplyEffectsAsync_ResetsLivePreviewEffectsAfterExport()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 1.5);
        var vm = harness.Create<StudioViewModel>();
        await vm.InitializeAsync(null);

        vm.SetTempo(1.2);
        vm.SetPitch(0.9);
        vm.SetBassGainDb(4.0);
        vm.OutputFormat = AudioOutputFormat.Wav;

        await vm.ApplyEffectsAsync();
        await vm.LastSubmittedJob!.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SyncFromLibrary();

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
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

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
        using var harness = new TestServiceContainer();
        harness.Downloader.OnDownload = (_, _, _) =>
            throw new SoundChanger.Core.Services.UserFacingException("YouTube download blocked.");
        var vm = harness.Create<StudioViewModel>();

        await vm.InitializeAsync("dQw4w9WgXcQ");
        await vm.LastSubmittedJob!.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SyncFromLibrary();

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
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();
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
        using var harness = new TestServiceContainer();
        var file = harness.Workspace.AddMetadataTrack("song");
        var vm = harness.Create<StudioViewModel>();
        await vm.InitializeAsync(null);

        Assert.False(vm.ConsumePendingScrollToEditor());

        vm.OpenTrackVersion(file.Id);

        Assert.True(vm.ConsumePendingScrollToEditor());
        Assert.False(vm.ConsumePendingScrollToEditor());
    }

    [Fact]
    public async Task SearchYoutubeAsync_IgnoresConcurrentInvocationsWhileBusy()
    {
        var gate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>();
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = (_, _, _, _) => gate.Task;
        var vm = harness.Create<StudioViewModel>();

        vm.YoutubeSearchQuery = "synthwave";

        var first = vm.SearchYoutubeAsync();
        Assert.True(vm.IsBusy);
        Assert.Equal(StudioOperation.SearchingYoutube, vm.ActiveOperation);

        await vm.SearchYoutubeAsync();
        Assert.Equal(1, harness.Catalog.SearchCalls);

        gate.SetResult(([TestYoutubeData.Track()], null));
        await first;

        Assert.False(vm.IsBusy);
        Assert.Single(vm.YoutubeSearchResults!);
    }

    [Fact]
    public async Task InitializeAsync_TracksCurrentTrackAndPreviousNavigationState()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddMetadataTrack("a");
        var second = harness.Workspace.AddMetadataTrack("b");
        var vm = harness.Create<StudioViewModel>();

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
        using var harness = new TestServiceContainer()
            .WithRateLimit(o =>
            {
                o.Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 };
                o.GuestSearch = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 };
            });
        var vm = harness.Create<StudioViewModel>();

        vm.YoutubeSearchQuery = "synthwave";
        await vm.SearchYoutubeAsync();
        Assert.Null(vm.YoutubeSearchError);

        await vm.SearchYoutubeAsync();

        Assert.Equal(1, harness.Catalog.SearchCalls);
        Assert.StartsWith("Too many requests", vm.YoutubeSearchError, StringComparison.Ordinal);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task LoadYoutubeTrackAsync_DoesNotConsumeDownloadPermitWhenTrackAlreadyLoaded()
    {
        using var harness = new TestServiceContainer()
            .WithRateLimit(o => o.Download = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.Workspace.AddWaveTrack("cached.wav", seconds: 0.5, videoId: "dQw4w9WgXcQ");
        harness.ExhaustRateLimit(RateLimitedAction.Download);
        var vm = harness.Create<StudioViewModel>();

        await vm.LoadYoutubeTrackAsync("dQw4w9WgXcQ");

        Assert.Null(vm.YoutubeSearchError);
        Assert.True(vm.PendingScrollToEditor);
    }

    [Fact]
    public async Task SearchYoutubeAsync_DoesNotLeakRawInvalidOperationExceptionMessages()
    {
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = (_, _, _, _) => Task.FromException<(IReadOnlyList<YoutubeTrack>, string?)>(
            new InvalidOperationException("YouTube is not configured. Set YoutubeApiSettings:ApiKey."));
        var vm = harness.Create<StudioViewModel>();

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

        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = async (_, _, _, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return ([], null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                wasCanceled = true;
                throw;
            }
        };
        var vm = harness.Create<StudioViewModel>();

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
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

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
        using var harness = new TestServiceContainer();
        harness.JsRuntime.OnInvoke = (id, _) =>
            id == "soundChanger.uploadSelectedFile"
                ? new StudioViewModel.UploadResult("error", null, "File type rejected.")
                : null;
        var vm = harness.Create<StudioViewModel>();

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
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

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
        using var harness = new TestServiceContainer();
        var track = harness.Workspace.AddWaveTrack("uploaded.wav", seconds: 0.5);
        harness.JsRuntime.OnInvoke = (id, _) =>
            id == "soundChanger.uploadSelectedFile"
                ? new StudioViewModel.UploadResult("ok", track.Id, null)
                : null;
        var vm = harness.Create<StudioViewModel>();

        await vm.UploadSelectedFileAsync();

        Assert.Null(vm.OperationError);
        Assert.Equal(track.Id, vm.CurrentTrack?.Id);
        Assert.True(vm.PendingScrollToEditor);
    }

    [Fact]
    public async Task InitializeAsync_WithTrackId_ReplacesHistoryEntryWithRoot()
    {
        using var harness = new TestServiceContainer();
        var track = harness.Workspace.AddWaveTrack("cut.wav", seconds: 0.5);
        var vm = harness.Create<StudioViewModel>();

        var handled = await vm.InitializeAsync(null, track.Id);

        Assert.True(handled);
        Assert.Equal(track.Id, vm.CurrentTrack?.Id);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
        Assert.True(harness.Navigation.LastReplace);
        Assert.False(harness.Navigation.LastForceLoad);
    }

    [Fact]
    public async Task InitializeAsync_WithExistingVideoId_ReplacesHistoryEntryWithRoot()
    {
        using var harness = new TestServiceContainer();
        var track = harness.Workspace.AddWaveTrack("cached.wav", seconds: 0.5, videoId: "dQw4w9WgXcQ");
        var vm = harness.Create<StudioViewModel>();

        var handled = await vm.InitializeAsync("dQw4w9WgXcQ");

        Assert.True(handled);
        Assert.Equal(track.Id, vm.CurrentTrack?.Id);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
        Assert.True(harness.Navigation.LastReplace);
        Assert.False(harness.Navigation.LastForceLoad);
    }

    [Fact]
    public async Task InitializeAsync_WhenBusyAndTrackNotLoaded_SetsErrorWithoutClearingNavigation()
    {
        var gate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>();
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = (_, _, _, _) => gate.Task;
        var vm = harness.Create<StudioViewModel>();
        vm.YoutubeSearchQuery = "ambient";

        var searchTask = vm.SearchYoutubeAsync();
        Assert.True(vm.IsBusy);

        var handled = await vm.InitializeAsync("dQw4w9WgXcQ");

        Assert.False(handled);
        Assert.Null(harness.Navigation.LastNavigatedUri);
        Assert.Equal(SoundChanger.Core.Services.UserFacingException.WorkspaceBusyMessage, vm.OperationError);
        Assert.Null(vm.YoutubeSearchError);

        gate.SetResult(([], null));
        await searchTask;
    }

    [Fact]
    public async Task InitializeAsync_RequireConfirmation_DoesNotDownload_SetsPending()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        var initialized = await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);

        Assert.True(initialized);
        Assert.Equal("dQw4w9WgXcQ", vm.PendingDeepLinkVideoId);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Null(harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task ConfirmDeepLink_Downloads()
    {
        using var harness = new TestServiceContainer();
        var downloadedPath = SoundChanger.Tests.Testing.Audio.AudioTestFiles.WriteWave(
            harness.Workspace.RootPath,
            "deep-link.wav",
            seconds: 0.5);
        harness.Downloader.WithDownloadResult(
            new YoutubeTrack { Id = "dQw4w9WgXcQ", Title = "Confirmed Track" },
            downloadedPath);
        var vm = harness.Create<StudioViewModel>();

        await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);
        Assert.Equal("dQw4w9WgXcQ", vm.PendingDeepLinkVideoId);

        await vm.ConfirmDeepLinkAsync();
        await vm.LastSubmittedJob!.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SyncFromLibrary();

        Assert.Null(vm.PendingDeepLinkVideoId);
        Assert.Equal(1, harness.Downloader.DownloadCalls);
        Assert.NotNull(vm.CurrentTrack);
        Assert.Equal("dQw4w9WgXcQ", vm.CurrentTrack.VideoId);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task ExistingTrack_NoConfirmationNeeded()
    {
        using var harness = new TestServiceContainer();
        var added = harness.Workspace.AddWaveTrack("existing.wav", seconds: 0.5, videoId: "dQw4w9WgXcQ");
        var vm = harness.Create<StudioViewModel>();

        await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);

        Assert.Null(vm.PendingDeepLinkVideoId);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Equal(added.Id, vm.CurrentTrack?.Id);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task DismissDeepLink_ClearsPendingAndNavigatesHome()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        await vm.InitializeAsync("dQw4w9WgXcQ", requireConfirmation: true);
        vm.DismissDeepLink();

        Assert.Null(vm.PendingDeepLinkVideoId);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
        Assert.Equal("/", harness.Navigation.LastNavigatedUri);
    }

    [Fact]
    public async Task Dispose_BeforeOrDuringAsyncOperation_ExitsCleanlyWithoutError()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();
        vm.Dispose();

        vm.YoutubeSearchQuery = "test query";
        await vm.SearchYoutubeAsync();
        await vm.LoadYoutubeTrackAsync("dQw4w9WgXcQ");

        Assert.Null(vm.YoutubeSearchError);
        Assert.Null(vm.OperationError);
        Assert.Equal(0, harness.Catalog.SearchCalls);
    }

    [Fact]
    public void ApplyPreset_UpdatesEffectsPreservesFormatAndHighlightsActivePreset()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();
        vm.OutputFormat = AudioOutputFormat.Wav;
        vm.Mp3BitrateKbps = 320;

        vm.ApplyPreset(BuiltInAudioPresets.Nightcore);

        Assert.Equal(1.25, vm.Settings.Tempo);
        Assert.Equal(1.25, vm.Settings.Pitch);
        Assert.Equal(0.0, vm.Settings.BassGainDb);
        Assert.Equal(AudioOutputFormat.Wav, vm.Settings.OutputFormat);
        Assert.Equal(320, vm.Settings.Mp3BitrateKbps);
        Assert.True(vm.IsPresetActive(BuiltInAudioPresets.Nightcore));
        Assert.False(vm.IsPresetActive(BuiltInAudioPresets.BassBoosted));

        vm.ApplyPreset(BuiltInAudioPresets.BassBoosted);
        Assert.Equal(1.0, vm.Settings.Tempo);
        Assert.Equal(1.0, vm.Settings.Pitch);
        Assert.Equal(6.0, vm.Settings.BassGainDb);
        Assert.True(vm.IsPresetActive(BuiltInAudioPresets.BassBoosted));
    }

    [Fact]
    public void PitchSemitoneMode_ConvertsSemitonesToRatioAndFlagsBelowRangePitch()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        Assert.Equal(PitchDisplayMode.Ratio, vm.PitchMode);
        Assert.False(vm.IsSemitonePitchMode);

        vm.SetPitchMode(PitchDisplayMode.Semitones);
        Assert.True(vm.IsSemitonePitchMode);

        vm.SetPitchSemitones(7);
        Assert.Equal(1.4983, vm.Settings.Pitch);
        Assert.Equal(7, vm.PitchSemitoneSliderValue);
        Assert.True(vm.IsPitchSnappedToSemitone);
        Assert.False(vm.ShowPitchBelowSemitoneRangeHint);

        // Non-integer preset pitch (Nightcore 1.25x = +3.86 st) is marked unsnapped until adjusted.
        vm.ApplyPreset(BuiltInAudioPresets.Nightcore);
        Assert.Equal(4, vm.PitchSemitoneSliderValue);
        Assert.False(vm.IsPitchSnappedToSemitone);

        // Slightly below 1.0x rounds cleanly to integer 0 (never "-0").
        vm.SetPitch(0.99);
        Assert.Equal(0, vm.PitchSemitoneSliderValue);
        Assert.Equal("0", vm.PitchSemitoneSliderValue.ToString(System.Globalization.CultureInfo.InvariantCulture));

        vm.SetPitchSemitones(-12);
        Assert.Equal(0.5, vm.Settings.Pitch);
        Assert.True(vm.IsPitchSnappedToSemitone);

        vm.SetPitch(0.2);
        Assert.True(vm.ShowPitchBelowSemitoneRangeHint);
        Assert.False(vm.IsPitchSnappedToSemitone);

        vm.SetPitchMode(PitchDisplayMode.Ratio);
        Assert.False(vm.ShowPitchBelowSemitoneRangeHint);
    }

    [Fact]
    public async Task GuestPresets_LoadSanitizedFromLocalStorage_SaveAndDeleteAtomically()
    {
        using var harness = new TestServiceContainer();
        var storedPayload = new List<StudioPresetService.GuestPresetDto>
        {
            new("../bad", "  Chill   Vibe ", 0.85, 0.9439, 1.0, 3.5, 1.0),
            new("dup", "chill vibe", 1.2, 1.2, 1.0, 0.0, 1.0),
            new("empty", "   ", 1.0, 1.0, 1.0, 0.0, 1.0)
        };
        var upsertCalls = 0;
        var removeCalls = 0;

        harness.JsRuntime.OnInvoke = (id, args) =>
        {
            if (id == "soundChanger.presets.load")
            {
                return storedPayload;
            }

            if (id == "soundChanger.presets.upsert")
            {
                upsertCalls++;
                var incoming = (StudioPresetService.GuestPresetDto)args![0]!;
                var next = new List<StudioPresetService.GuestPresetDto> { incoming };
                next.AddRange(storedPayload);
                storedPayload = next;
                return new StudioPresetService.GuestPresetMutationResult("ok", storedPayload);
            }

            if (id == "soundChanger.presets.remove")
            {
                removeCalls++;
                var removeId = (string)args![0]!;
                storedPayload = storedPayload.Where(p => p.Id != removeId).ToList();
                return new StudioPresetService.GuestPresetMutationResult("ok", storedPayload);
            }

            return null;
        };

        var vm = harness.Create<StudioViewModel>();
        Assert.False(vm.IsPresetStorageSynced);
        Assert.True(await vm.LoadUserPresetsAsync());

        var loaded = Assert.Single(vm.UserPresets);
        Assert.Equal("Chill Vibe", loaded.Name);
        Assert.Equal(3.5, loaded.BassGainDb);

        vm.SetTempo(1.15);
        vm.SetPitchSemitones(2);
        vm.OpenSavePresetForm();
        vm.NewPresetName = "My Bright";
        await vm.SaveCurrentPresetAsync();

        Assert.Null(vm.PresetError);
        Assert.False(vm.IsPresetSaveFormOpen);
        Assert.Equal(2, vm.UserPresets.Count);
        Assert.Equal("My Bright", vm.UserPresets[0].Name);
        Assert.Equal(1, upsertCalls);
        Assert.Equal(0, harness.PresetStore.SaveCalls);

        await vm.DeleteUserPresetAsync(vm.UserPresets[0].Id);
        Assert.Single(vm.UserPresets);
        Assert.Equal(1, removeCalls);
    }

    [Fact]
    public async Task GuestPresets_TransientLoadFailureRetries_AndStorageErrorsSurfaceInline()
    {
        using var harness = new TestServiceContainer();
        var loadAttempts = 0;
        harness.JsRuntime.OnInvoke = (id, _) => id switch
        {
            "soundChanger.presets.load" => ++loadAttempts == 1
                ? null
                : new List<StudioPresetService.GuestPresetDto> { new("id-1", "Recovered", 1.1, 1.0, 1.0, 2.0, 1.0) },
            "soundChanger.presets.upsert" => new StudioPresetService.GuestPresetMutationResult("limit", null),
            _ => null
        };
        var vm = harness.Create<StudioViewModel>();

        // First load fails transiently -> should not lock out retry.
        Assert.False(await vm.LoadUserPresetsAsync());
        Assert.Empty(vm.UserPresets);

        // Retry succeeds.
        Assert.True(await vm.LoadUserPresetsAsync());
        Assert.Single(vm.UserPresets);

        // Limit error surfaces inline without mutating list or closing the form.
        vm.OpenSavePresetForm();
        vm.NewPresetName = "Over Cap";
        await vm.SaveCurrentPresetAsync();

        Assert.Equal(AudioPreset.MaxPresetsReachedMessage, vm.PresetError);
        Assert.Single(vm.UserPresets);
        Assert.True(vm.IsPresetSaveFormOpen);
    }

    [Fact]
    public async Task AuthenticatedPresets_UsePresetStoreInsteadOfLocalStorage()
    {
        using var harness = new TestServiceContainer()
            .WithUser(FakeUserContext.Authenticated(userId: "google:preset-user"));
        var vm = harness.Create<StudioViewModel>();

        Assert.True(vm.IsPresetStorageSynced);

        vm.OpenSavePresetForm();
        vm.NewPresetName = "   ";
        await vm.SaveCurrentPresetAsync();
        Assert.NotNull(vm.PresetError);

        vm.NewPresetName = "Club Bass";
        Assert.Null(vm.PresetError);
        vm.SetBassGainDb(7.5);
        await vm.SaveCurrentPresetAsync();

        Assert.Null(vm.PresetError);
        Assert.Single(vm.UserPresets);
        Assert.Equal(1, harness.PresetStore.SaveCalls);
        #pragma warning disable BL0016
        Assert.Equal(0, harness.JsRuntime.CountCalls("soundChanger.presets.upsert"));
        #pragma warning restore BL0016

        var savedId = vm.UserPresets[0].Id;
        await vm.DeleteUserPresetAsync(savedId);

        Assert.Empty(vm.UserPresets);
        Assert.Equal(1, harness.PresetStore.DeleteCalls);
    }

    [Fact]
    public async Task ApplyEffectsAsync_SurvivesViewModelDisposalAndRegistersTrackInWorkspace()
    {
        using var harness = new TestServiceContainer();
        harness.Workspace.AddWaveTrack("source.wav", seconds: 1.5);
        var vm = harness.Create<StudioViewModel>();
        await vm.InitializeAsync(null);
        vm.OutputFormat = AudioOutputFormat.Wav;
        vm.SetTempo(1.15);

        await vm.ApplyEffectsAsync();
        Assert.NotNull(vm.LastSubmittedJob);
        var handle = vm.LastSubmittedJob!;

        // Simulate immediate navigation away from Studio.
        vm.Dispose();

        var completed = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(SoundChanger.Core.Jobs.AudioJobStatus.Completed, completed.Status);
        Assert.Equal(2, harness.Workspace.AudioService.GetTracks().Count);
    }

    [Fact]
    public async Task LoadYoutubeTrackAsync_DeduplicatesActiveDownloadWithoutChargingRateLimitTwice()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new TestServiceContainer()
            .WithRateLimit(o =>
            {
                o.Download = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 };
            });
        harness.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            var file = SoundChanger.Tests.Testing.Audio.AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
            return (new YoutubeTrack { Id = videoId, Title = "Dup Track" }, file);
        };
        var vm = harness.Create<StudioViewModel>();

        await vm.LoadYoutubeTrackAsync("dQw4w9WgXcQ", "Dup Track");
        Assert.NotNull(vm.LastSubmittedJob);
        var firstJob = vm.LastSubmittedJob!;

        // Second click on same video while active should reuse active job and not hit rate limit.
        await vm.LoadYoutubeTrackAsync("dQw4w9WgXcQ", "Dup Track");
        Assert.Null(vm.OperationError);
        Assert.Single(vm.ActiveDownloadJobs);

        gate.SetResult();
        var done = await firstJob.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SyncFromLibrary();

        Assert.Equal(SoundChanger.Core.Jobs.AudioJobStatus.Completed, done.Status);
        Assert.Equal(1, harness.Downloader.DownloadCalls);
        Assert.Equal("dQw4w9WgXcQ", vm.CurrentTrack?.VideoId);
    }

    [Fact]
    public async Task StudioViewModel_ReturningToStudio_HydratesTrackAndLivePreviewFromPlayerDock()
    {
        using var harness = new TestServiceContainer();
        var first = harness.Workspace.AddWaveTrack("first.wav", seconds: 0.6);
        _ = harness.Workspace.AddWaveTrack("second.wav", seconds: 0.6);

        var firstVm = harness.Create<StudioViewModel>();
        await firstVm.InitializeAsync(null);
        firstVm.OpenTrackVersion(first.Id);
        firstVm.SetTempo(1.25);
        firstVm.ToggleLivePreview();

        // Simulate leaving Studio (disposing page VM) and coming back with a new StudioViewModel.
        firstVm.Dispose();

        var returnedVm = harness.Create<StudioViewModel>();
        await returnedVm.InitializeAsync(null);

        Assert.Equal(first.Id, returnedVm.CurrentTrack?.Id);
        Assert.Equal(1.25, returnedVm.Settings.Tempo);
        Assert.True(returnedVm.IsLivePreviewEnabled);
    }

    [Fact]
    public void SetTempo_OutOfRange_StoresClamped()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        vm.SetTempo(99.0);
        Assert.Equal(AudioRanges.MaxTempo, vm.Settings.Tempo);

        vm.SetTempo(0.01);
        Assert.Equal(AudioRanges.MinTempo, vm.Settings.Tempo);
    }

    [Fact]
    public async Task ActiveOperation_ReflectsRunningCommand()
    {
        var uploadGate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searchGate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = (_, _, _, _) => searchGate.Task;
        harness.JsRuntime.OnInvokeAsync = (id, _, _) =>
            id == "soundChanger.uploadSelectedFile"
                ? uploadGate.Task
                : Task.FromResult<object?>(null);
        var vm = harness.Create<StudioViewModel>();

        Assert.Equal(StudioOperation.None, vm.ActiveOperation);

        var uploadTask = vm.UploadSelectedFileAsync();
        Assert.True(vm.IsBusy);
        Assert.Equal(StudioOperation.Uploading, vm.ActiveOperation);
        Assert.True(vm.IsUploading);

        uploadGate.SetResult(new StudioViewModel.UploadResult("empty", null, null));
        await uploadTask;

        Assert.False(vm.IsBusy);
        Assert.Equal(StudioOperation.None, vm.ActiveOperation);
        Assert.False(vm.IsUploading);

        vm.YoutubeSearchQuery = "synthwave";
        var searchTask = vm.SearchYoutubeAsync();
        Assert.True(vm.IsBusy);
        Assert.Equal(StudioOperation.SearchingYoutube, vm.ActiveOperation);

        searchGate.SetResult(([], null));
        await searchTask;

        Assert.False(vm.IsBusy);
        Assert.Equal(StudioOperation.None, vm.ActiveOperation);
    }

    [Fact]
    public async Task ChangingCurrentTrack_ClearsDownloadError_RefreshDoesNot()
    {
        using var harness = new TestServiceContainer()
            .WithRateLimit(o => o.Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        var first = harness.Workspace.AddWaveTrack("first.wav", seconds: 0.5);
        var second = harness.Workspace.AddWaveTrack("second.wav", seconds: 0.5);
        harness.ExhaustRateLimit(RateLimitedAction.Process);
        var dock = harness.Get<PlayerDockState>();
        var vm = harness.Create<StudioViewModel>();

        await vm.InitializeAsync(null);
        Assert.Equal(second.Id, vm.CurrentTrack?.Id);

        await dock.RequestDownloadAsync(harness.Workspace, second.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(dock.ErrorMessage);

        // Refreshing the library for the same track preserves the download error.
        vm.SyncFromLibrary();
        Assert.NotNull(dock.ErrorMessage);

        // Switching to a different track clears the download error.
        vm.OpenTrackVersion(first.Id);
        Assert.Equal(first.Id, vm.CurrentTrack?.Id);
        Assert.Null(dock.ErrorMessage);
    }

    [Fact]
    public void ToggleNormalizeLoudness_TogglesSettingClampsVolumeAndResetClearsIt()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        Assert.False(vm.Settings.NormalizeLoudness);

        vm.SetVolume(5.0);
        Assert.Equal(5.0, vm.Settings.Volume);

        vm.ToggleNormalizeLoudness();
        Assert.True(vm.Settings.NormalizeLoudness);
        Assert.Equal(AudioRanges.MaxNormalizedVolume, vm.Settings.Volume);

        vm.SetVolume(4.0);
        Assert.Equal(AudioRanges.MaxNormalizedVolume, vm.Settings.Volume);

        vm.ResetEffects();
        Assert.False(vm.Settings.NormalizeLoudness);
        Assert.Equal(AudioRanges.DefaultVolume, vm.Settings.Volume);
    }

    [Fact]
    public void SetVolumeDb_ConvertsAndClampsUnderNormalization()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        Assert.Equal(0.0, vm.VolumeDb);

        vm.SetVolumeDb(30.0);
        Assert.Equal(AudioRanges.MaxVolume, vm.Settings.Volume);
        Assert.Equal(30.0, vm.VolumeDb);

        vm.SetVolumeDb(-30.0);
        Assert.Equal(-30.0, vm.VolumeDb);

        vm.ToggleNormalizeLoudness();
        vm.SetVolumeDb(20.0);
        Assert.Equal(AudioRanges.MaxNormalizedVolume, vm.Settings.Volume);
        Assert.Equal(AudioRanges.MaxNormalizedVolumeDb, vm.VolumeDb);
    }

    [Fact]
    public async Task OnboardingHeroAndAddTrack_CollapseWhenFirstTrackLoadsAndRestoreWhenEmpty()
    {
        using var harness = new TestServiceContainer();
        var vm = harness.Create<StudioViewModel>();

        Assert.True(vm.ShowOnboardingHero);
        Assert.False(vm.CanCollapseAddTrack);
        Assert.True(vm.IsAddTrackExpanded);

        // Cannot collapse add-track while empty.
        vm.ToggleAddTrack();
        Assert.True(vm.IsAddTrackExpanded);

        // Upload first track -> hero hides and add-track collapses automatically.
        var uploaded = harness.Workspace.AddWaveTrack("first.wav", seconds: 0.5);
        harness.JsRuntime.OnInvokeAsync = (id, _, _) =>
            id == "soundChanger.uploadSelectedFile"
                ? Task.FromResult<object?>(new StudioViewModel.UploadResult("ok", uploaded.Id, null))
                : Task.FromResult<object?>(null);
        await vm.UploadSelectedFileAsync();

        Assert.False(vm.ShowOnboardingHero);
        Assert.True(vm.CanCollapseAddTrack);
        Assert.False(vm.IsAddTrackExpanded);

        // User can toggle add-track open and closed while editing.
        vm.ToggleAddTrack();
        Assert.True(vm.IsAddTrackExpanded);

        // Loading a YouTube track while expanded collapses add-track again on completion.
        const string videoId = "dQw4w9WgXcQ";
        harness.Downloader.WithDownloadResult(
            new YoutubeTrack { Id = videoId, Title = "Second track" },
            SoundChanger.Tests.Testing.Audio.AudioTestFiles.WriteWave(harness.Workspace.RootPath, "yt.wav", seconds: 0.5));
        await vm.LoadYoutubeTrackAsync(videoId);
        await vm.LastSubmittedJob!.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SyncFromLibrary();

        Assert.False(vm.ShowOnboardingHero);
        Assert.False(vm.IsAddTrackExpanded);

        // Deleting all tracks restores hero and expanded add-track panel.
        vm.ToggleAddTrack();
        Assert.True(vm.IsAddTrackExpanded);
        foreach (var track in vm.SessionTracks.ToArray())
        {
            vm.DeleteTrackVersion(track.Id);
        }

        Assert.False(vm.HasCurrentTrack);
        Assert.True(vm.ShowOnboardingHero);
        Assert.False(vm.CanCollapseAddTrack);
        Assert.True(vm.IsAddTrackExpanded);
    }
}
