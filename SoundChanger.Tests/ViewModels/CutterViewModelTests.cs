using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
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
        var vm = CreateViewModel(temp, out _);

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
        var vm = CreateViewModel(temp, out var audioService);
        audioService.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.True(vm.IsReady);

        var notifications = 0;
        vm.StateChanged += () => notifications++;

        await vm.CutAsync(startSeconds: 5, endSeconds: 2);

        Assert.True(vm.IsReady);
        Assert.Null(vm.LoadError);
        Assert.NotNull(vm.ActionError);
        Assert.True(notifications > 0);

        vm.DismissActionError();
        Assert.Null(vm.ActionError);
    }

    private static CutterViewModel CreateViewModel(TempDirectory temp, out AudioService audioService)
    {
        var options = new AudioStorageOptions { RootPath = temp.Path };
        audioService = new AudioService(options, new StubDownloader());
        var cutterService = new CutterService(audioService, options);
        return new CutterViewModel(cutterService, audioService, new FakeNavigationManager());
    }

    private sealed class StubDownloader : IYoutubeDownloader
    {
        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId, CancellationToken cancellationToken = default) =>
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
