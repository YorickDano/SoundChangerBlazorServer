using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class CutterViewModelTests
{
    [Fact]
    public async Task InitializeAsync_WithNoLoadedTrack_SetsLoadError()
    {
        using var temp = new TempDirectory();
        var vm = CreateViewModel(temp, out _, out _);

        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        Assert.False(vm.IsReady);
        Assert.NotNull(vm.LoadError);
        Assert.Null(vm.ActionError);
    }

    [Fact]
    public async Task CutAsync_WithInvalidRange_SetsActionErrorAndKeepsCutterReady()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "song.wav", seconds: 2.0);
        var vm = CreateViewModel(temp, out var audioService, out _);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.True(vm.IsReady);

        var notifications = 0;
        vm.StateChanged += () => notifications++;

        await vm.CutAsync(startSeconds: 5, endSeconds: 2, TestContext.Current.CancellationToken);

        Assert.True(vm.IsReady);
        Assert.Null(vm.LoadError);
        Assert.NotNull(vm.ActionError);
        Assert.True(notifications > 0);

        vm.DismissActionError();
        Assert.Null(vm.ActionError);
    }

    [Fact]
    public async Task CutAsync_KeepSelection_CreatesCutAndPrependsToList()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "track.wav", seconds: 3.0);
        var vm = CreateViewModel(temp, out var audioService, out _);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        vm.SetFadeIn(0.1);
        vm.SetFadeOut(0.1);

        await vm.CutAsync(0.5, 2.0, TestContext.Current.CancellationToken);

        Assert.Null(vm.ActionError);
        Assert.NotNull(vm.StatusMessage);
        Assert.Single(vm.Cutters);
        Assert.Equal(vm.Cutters[0].FileName, vm.NewestCutFileName);
        Assert.True(File.Exists(vm.Cutters[0].FilePath));
        Assert.InRange(vm.Cutters[0].Duration.TotalSeconds, 1.45, 1.55);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_WithCrossfade_StitchesAudio()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "track.wav", seconds: 3.0);
        var vm = CreateViewModel(temp, out var audioService, out _);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.SetMode(AudioCutMode.RemoveSelection);
        vm.SetCrossfade(0.2);
        vm.SetOutputFormat(AudioOutputFormat.Wav);

        await vm.CutAsync(1.0, 2.0, TestContext.Current.CancellationToken);

        Assert.Null(vm.ActionError);
        Assert.Single(vm.Cutters);
        Assert.Contains("Cut Out", vm.Cutters[0].Title);
        Assert.InRange(vm.Cutters[0].Duration.TotalSeconds, 1.75, 1.85);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_EntireTrack_SetsActionError()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "track.wav", seconds: 2.0);
        var vm = CreateViewModel(temp, out var audioService, out _);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.SetMode(AudioCutMode.RemoveSelection);

        await vm.CutAsync(0.0, 2.0, TestContext.Current.CancellationToken);

        Assert.NotNull(vm.ActionError);
        Assert.Empty(vm.Cutters);
    }

    [Fact]
    public async Task LoadCutAsSourceAndDelete_ProtectsActiveSourceAndAllowsDeletingOthers()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 3.0);
        var vm = CreateViewModel(temp, out var audioService, out var nav);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));
        var originalId = audioService.GetCurrentFile().Id;

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        await vm.CutAsync(0.5, 2.0, TestContext.Current.CancellationToken);

        var cutFile = vm.Cutters[0];
        var loaded = await vm.LoadCutAsSourceAsync(cutFile.FileName, TestContext.Current.CancellationToken);

        Assert.True(loaded);
        Assert.Equal(cutFile.FilePath, vm.CurrentFile!.FilePath);

        // Deleting the active source is blocked.
        await vm.DeleteCutAsync(cutFile.FileName, TestContext.Current.CancellationToken);
        Assert.NotNull(vm.ActionError);
        Assert.True(File.Exists(cutFile.FilePath));

        // Switching back to original allows deleting the cut.
        var switched = await vm.SelectTrackAsync(originalId, TestContext.Current.CancellationToken);
        Assert.True(switched);
        await vm.DeleteCutAsync(cutFile.FileName, TestContext.Current.CancellationToken);
        Assert.Null(vm.ActionError);
        Assert.Empty(vm.Cutters);
        Assert.False(File.Exists(cutFile.FilePath));

        // Edit does not navigate when the cut is missing.
        vm.Edit("nonexistent");
        Assert.NotNull(vm.ActionError);
        Assert.Null(nav.LastNavigatedUri);
    }

    [Fact]
    public async Task Edit_OpensCutInStudioWithoutDuplicatingLibraryEntry()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 2.0);
        var vm = CreateViewModel(temp, out var audioService, out var nav);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.SetOutputFormat(AudioOutputFormat.Wav);
        await vm.CutAsync(0.2, 1.2, TestContext.Current.CancellationToken);

        var cutName = vm.Cutters[0].FileName;
        vm.Edit(cutName);
        vm.Edit(cutName);

        Assert.Equal("/", nav.LastNavigatedUri);
        Assert.False(nav.LastForceLoad);
        Assert.Equal(2, audioService.GetList().Count);
    }

    private static CutterViewModel CreateViewModel(
        TempDirectory temp,
        out IAudioService audioService,
        out FakeNavigationManager navigationManager)
    {
        var workspace = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.Path, new StubDownloader());
        audioService = workspace.AudioService;
        navigationManager = new FakeNavigationManager();
        var cutterService = new CutterService(workspace);
        return new CutterViewModel(
            cutterService,
            audioService,
            navigationManager,
            TestRateLimiters.Disabled(),
            FakeUserContext.Guest(workspace.WorkspaceKey));
    }

    private sealed class StubDownloader : IYoutubeDownloader
    {
        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId, string outputDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult((new YoutubeVideo(), string.Empty));

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IEnumerable<YoutubeVideo>>([]);

        public Task<YoutubePlaylist> GetPlaylistAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }
}
