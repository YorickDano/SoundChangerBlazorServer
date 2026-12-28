using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Jobs;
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
        AudioLimitsOptions? limits = null,
        AudioJobScheduler? jobScheduler = null,
        WorkspaceOptions? workspaceOptions = null,
        ILoggerFactory? loggerFactory = null,
        Func<string, long?>? availableFreeSpace = null)
    {
        Directory = new TestDirectory();
        Clock = clock ?? TestClock.Create();
        Downloader = downloader ?? new FakeYoutubeDownloader();
        var effectiveLimits = limits ?? new AudioLimitsOptions();
        var effectiveLoggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        JobScheduler = jobScheduler ?? new AudioJobScheduler(effectiveLimits, effectiveLoggerFactory.CreateLogger<AudioJobScheduler>());
        Instance = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = Directory.RootPath },
            Downloader,
            JobScheduler,
            Clock,
            effectiveLimits,
            effectiveLoggerFactory,
            workspaceOptions)
        {
            AvailableFreeSpace = availableFreeSpace ?? (static _ => null)
        };
    }

    public TestDirectory Directory { get; }

    public FakeTimeProvider Clock { get; }

    public FakeYoutubeDownloader Downloader { get; }

    public AudioJobScheduler JobScheduler { get; }

    public UserWorkspaceManager Instance { get; }

    public UserWorkspace CreateGuestWorkspace(out string workspaceKey)
    {
        workspaceKey = WorkspaceKey.CreateGuest();
        return (UserWorkspace)Instance.GetOrCreate(workspaceKey);
    }

    public UserWorkspace CreateUserWorkspace(string userId, out string workspaceKey)
    {
        workspaceKey = WorkspaceKey.ForUser(userId);
        return (UserWorkspace)Instance.GetOrCreate(workspaceKey);
    }

    public AudioFile AddWaveTrack(IUserWorkspace workspace, string name = "song.wav", double seconds = 2.0)
    {
        var path = AudioTestFiles.WriteWave(workspace.RootPath, name, seconds);
        var file = AudioFile.FromFilePath(path, workspace.RootPath);
        return workspace.AudioService.AddTrack(file);
    }

    public AudioFile AddTextFile(IUserWorkspace workspace, string name, string content)
    {
        System.IO.Directory.CreateDirectory(workspace.RootPath);
        var path = Path.Combine(workspace.RootPath, name);
        File.WriteAllText(path, content);
        var file = AudioFile.FromFilePath(path, workspace.RootPath);
        return workspace.AudioService.AddTrack(file);
    }

    public void Dispose()
    {
        Instance.Dispose();
        Directory.Dispose();
    }
}
