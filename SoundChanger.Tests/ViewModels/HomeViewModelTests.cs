using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class HomeViewModelTests
{
    [Fact]
    public void ResetSettings_RestoresEffectDefaultsAndKeepsOutputFormat()
    {
        using var temp = new TempDirectory();
        var vm = CreateViewModel(temp, out _);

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
        using var temp = new TempDirectory();
        var vm = CreateViewModel(temp, out _);

        Assert.True(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.False(vm.IsLivePreviewEnabled);

        vm.ToggleLivePreview();
        Assert.True(vm.IsLivePreviewEnabled);
    }

    [Fact]
    public async Task ChangeSoundAsync_ResetsLivePreviewEffectsAfterExport()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 1.5);
        var vm = CreateViewModel(temp, out var audioService);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));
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
        using var temp = new TempDirectory();
        var vm = CreateViewModel(temp, out _);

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
        using var temp = new TempDirectory();
        var vm = CreateViewModel(temp, out var audioService);
        var file = new AudioFile { FileName = "song", Extension = ".wav", Created = true };
        audioService.AddAudio(file);
        await vm.InitializeAsync(null);

        Assert.False(vm.ConsumePendingScrollToEditor());

        vm.ReturnTo(file.Id);

        Assert.True(vm.ConsumePendingScrollToEditor());
        Assert.False(vm.ConsumePendingScrollToEditor());
    }

    [Fact]
    public async Task SearchYoutubeAsync_IgnoresConcurrentInvocationsWhileLoading()
    {
        using var temp = new TempDirectory();
        var gate = new TaskCompletionSource<IEnumerable<YoutubeVideo>>();
        var downloader = new BlockingYoutubeDownloader(gate.Task);
        var vm = CreateViewModel(temp, out _, downloader);

        vm.YoutubeSearch = "synthwave";

        var first = vm.SearchYoutubeAsync();
        Assert.True(vm.IsLoading);

        await vm.SearchYoutubeAsync();
        Assert.Equal(1, downloader.SearchCalls);

        gate.SetResult([new YoutubeVideo { Id = "dQw4w9WgXcQ", Title = "Track" }]);
        await first;

        Assert.False(vm.IsLoading);
        Assert.Single(vm.Videos!);
    }

    [Fact]
    public async Task InitializeAsync_TracksCurrentFileAndPreviousNavigationState()
    {
        using var temp = new TempDirectory();
        var vm = CreateViewModel(temp, out var audioService);

        var first = new AudioFile { FileName = "a", Extension = ".wav", Created = true };
        var second = new AudioFile { FileName = "b", Extension = ".wav", Created = true };
        audioService.AddAudio(first);
        audioService.AddAudio(second);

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
        using var temp = new TempDirectory();
        var downloader = new BlockingYoutubeDownloader(Task.FromResult<IEnumerable<YoutubeVideo>>([]));
        var workspace = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.Path, downloader);
        var limiter = new ActionRateLimiter(Microsoft.Extensions.Options.Options.Create(new RateLimitOptions
        {
            Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 }
        }));
        var vm = new HomeViewModel(
            workspace.AudioService,
            new AudioUploadService(workspace),
            downloader,
            new FakeNavigationManager(),
            limiter,
            FakeUserContext.Guest(workspace.WorkspaceKey));

        vm.YoutubeSearch = "synthwave";
        await vm.SearchYoutubeAsync();
        Assert.Null(vm.YoutubeSearchError);

        await vm.SearchYoutubeAsync();

        Assert.Equal(1, downloader.SearchCalls);
        Assert.StartsWith("Too many requests", vm.YoutubeSearchError, StringComparison.Ordinal);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task ModifyVideoAsync_DoesNotConsumeDownloadPermitWhenTrackAlreadyLoaded()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "cached.wav", seconds: 0.5);
        var downloader = new BlockingYoutubeDownloader(Task.FromResult<IEnumerable<YoutubeVideo>>([]));
        using var workspace = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.Path, downloader);
        var loaded = AudioFile.Init(wavePath, temp.Path);
        loaded.VideoId = "dQw4w9WgXcQ";
        workspace.AudioService.AddAudio(loaded);

        using var limiter = TestRateLimiters.WithOptions(new RateLimitOptions
        {
            Download = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 }
        });
        var userContext = FakeUserContext.Guest(workspace.WorkspaceKey);
        // Exhaust the download permit completely.
        limiter.EnsureAllowed(RateLimitedAction.Download, userContext.Current);

        var vm = new HomeViewModel(
            workspace.AudioService,
            new AudioUploadService(workspace),
            downloader,
            new FakeNavigationManager(),
            limiter,
            userContext);

        await vm.ModifyVideoAsync("dQw4w9WgXcQ");

        Assert.Null(vm.YoutubeSearchError);
        Assert.True(vm.PendingScrollToEditor);
    }

    [Fact]
    public async Task SearchYoutubeAsync_DoesNotLeakRawInvalidOperationExceptionMessages()
    {
        using var temp = new TempDirectory();
        var failingTask = Task.FromException<IEnumerable<YoutubeVideo>>(
            new InvalidOperationException("YouTube is not configured. Set YoutubeApiSettings:ApiKey."));
        var downloader = new BlockingYoutubeDownloader(failingTask);
        using var vm = CreateViewModel(temp, out _, downloader);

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
        using var temp = new TempDirectory();
        var downloader = new CancellableYoutubeDownloader();
        var vm = CreateViewModel(temp, out _, downloader);

        vm.YoutubeSearch = "ambient";
        var searchTask = vm.SearchYoutubeAsync();
        await downloader.Started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        vm.Dispose();
        await searchTask;

        Assert.True(downloader.WasCanceled);
        Assert.Null(vm.YoutubeSearchError);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public void PreviewClampHints_ShowOnlyWhenLivePreviewEnabledAndBelowMinimum()
    {
        using var temp = new TempDirectory();
        using var vm = CreateViewModel(temp, out _);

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

    private sealed class CancellableYoutubeDownloader : IYoutubeDownloader
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WasCanceled { get; private set; }

        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId, string outputDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult((new YoutubeVideo(), string.Empty));

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public async Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
            string query, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                return [];
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WasCanceled = true;
                throw;
            }
        }

        public Task<YoutubePlaylist> GetPlaylistAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }

    private static HomeViewModel CreateViewModel(
        TempDirectory temp,
        out IAudioService audioService,
        IYoutubeDownloader? downloader = null)
    {
        downloader ??= new BlockingYoutubeDownloader(Task.FromResult<IEnumerable<YoutubeVideo>>([]));
        var workspace = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.Path, downloader);
        audioService = workspace.AudioService;
        var uploadService = new AudioUploadService(workspace);
        return new HomeViewModel(
            audioService,
            uploadService,
            downloader,
            new FakeNavigationManager(),
            TestRateLimiters.Disabled(),
            FakeUserContext.Guest(workspace.WorkspaceKey));
    }

    private sealed class BlockingYoutubeDownloader(Task<IEnumerable<YoutubeVideo>> searchTask) : IYoutubeDownloader
    {
        public int SearchCalls { get; private set; }

        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId, string outputDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult((new YoutubeVideo(), string.Empty));

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
            string query, CancellationToken cancellationToken = default)
        {
            SearchCalls++;
            return searchTask;
        }

        public Task<YoutubePlaylist> GetPlaylistAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }
}
