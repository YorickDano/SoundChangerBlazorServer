using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

public class CutterServiceIsolationTests
{
    [Fact]
    public async Task LoadAndDelete_IsolatesCutsStrictlyPerWorkspace()
    {
        using var temp = new TempDirectory();
        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var wsA = manager.GetOrCreate(WorkspaceKey.CreateGuest());
        var wsB = manager.GetOrCreate(WorkspaceKey.CreateGuest());
        Directory.CreateDirectory(wsA.RootPath);
        Directory.CreateDirectory(wsB.RootPath);

        var songA = AudioTestData.CreateWave(wsA.RootPath, "songA.wav", seconds: 2.0);
        var songB = AudioTestData.CreateWave(wsB.RootPath, "songB.wav", seconds: 2.0);
        wsA.AudioService.AddAudio(AudioFile.Init(songA, wsA.RootPath));
        wsB.AudioService.AddAudio(AudioFile.Init(songB, wsB.RootPath));

        var cutterA = new CutterService(wsA);
        var cutterB = new CutterService(wsB);

        var cutB = await cutterB.CutAsync(
            wsB.AudioService.GetCurrentFile(),
            new AudioCutSettings { StartSeconds = 0.2, EndSeconds = 1.0, OutputFormat = AudioOutputFormat.Wav },
            TestContext.Current.CancellationToken);

        var stateA = await cutterA.LoadAsync(TestContext.Current.CancellationToken);
        var stateB = await cutterB.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Empty(stateA.Cutters);
        Assert.Single(stateB.Cutters);

        // User A cannot delete a cut file belonging to User B's workspace.
        var deleted = await cutterA.DeleteCutAsync(cutB, TestContext.Current.CancellationToken);
        Assert.False(deleted);
        Assert.True(File.Exists(cutB.FilePath));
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
