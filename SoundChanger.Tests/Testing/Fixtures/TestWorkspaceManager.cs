using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Audio;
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
        Clock = clock ?? TestClock.Create();
        Downloader = downloader ?? new FakeYoutubeDownloader();
        Instance = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = Directory.RootPath },
            Downloader,
            Clock,
            limits);
    }

    public TestDirectory Directory { get; }

    public FakeTimeProvider Clock { get; }

    public FakeYoutubeDownloader Downloader { get; }

    public UserWorkspaceManager Instance { get; }

    public IUserWorkspace CreateGuestWorkspace(out string workspaceKey)
    {
        workspaceKey = WorkspaceKey.CreateGuest();
        return Instance.GetOrCreate(workspaceKey);
    }

    public IUserWorkspace CreateUserWorkspace(string userId, out string workspaceKey)
    {
        workspaceKey = WorkspaceKey.ForUser(userId);
        return Instance.GetOrCreate(workspaceKey);
    }

    public AudioFile AddWaveTrack(IUserWorkspace workspace, string name = "song.wav", double seconds = 2.0)
    {
        var path = AudioTestFiles.WriteWave(workspace.RootPath, name, seconds);
        var file = AudioFile.FromFilePath(path, workspace.RootPath);
        workspace.AudioService.AddTrack(file);
        return file;
    }

    public AudioFile AddTextFile(IUserWorkspace workspace, string name, string content)
    {
        System.IO.Directory.CreateDirectory(workspace.RootPath);
        var path = Path.Combine(workspace.RootPath, name);
        File.WriteAllText(path, content);
        var file = AudioFile.FromFilePath(path, workspace.RootPath);
        workspace.AudioService.AddTrack(file);
        return file;
    }

    public void Dispose()
    {
        Instance.Dispose();
        Directory.Dispose();
    }
}
