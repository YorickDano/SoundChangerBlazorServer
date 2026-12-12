using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;

namespace SoundChanger.Tests.Testing.Fixtures;

internal sealed class TestWorkspaceManager : IDisposable
{
    public TestWorkspaceManager(
        FakeTimeProvider? clock = null,
        FakeYoutubeDownloader? downloader = null,
        AudioLimitsOptions? limits = null)
    {
        Directory = new TestDirectory();
        Clock = clock ?? TestOptions.Clock();
        Downloader = downloader ?? new FakeYoutubeDownloader();
        Manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = Directory.Path },
            Downloader,
            Clock,
            limits);
    }

    public TestDirectory Directory { get; }

    public FakeTimeProvider Clock { get; }

    public FakeYoutubeDownloader Downloader { get; }

    public UserWorkspaceManager Manager { get; }

    public IUserWorkspace CreateGuestWorkspace(out string workspaceKey)
    {
        workspaceKey = WorkspaceKey.CreateGuest();
        return Manager.GetOrCreate(workspaceKey);
    }

    public IUserWorkspace CreateUserWorkspace(string userId, out string workspaceKey)
    {
        workspaceKey = WorkspaceKey.ForUser(userId);
        return Manager.GetOrCreate(workspaceKey);
    }

    public AudioFile SeedWaveTrack(IUserWorkspace workspace, string name = "song.wav", double seconds = 2.0)
    {
        var path = AudioTestFiles.WriteWave(workspace.RootPath, name, seconds);
        var file = AudioFile.Init(path, workspace.RootPath);
        workspace.AudioService.AddAudio(file);
        return file;
    }

    public AudioFile SeedTextFile(IUserWorkspace workspace, string name, string content)
    {
        System.IO.Directory.CreateDirectory(workspace.RootPath);
        var path = Path.Combine(workspace.RootPath, name);
        File.WriteAllText(path, content);
        var file = AudioFile.Init(path, workspace.RootPath);
        workspace.AudioService.AddAudio(file);
        return file;
    }

    public void Dispose()
    {
        Manager.Dispose();
        Directory.Dispose();
    }
}
