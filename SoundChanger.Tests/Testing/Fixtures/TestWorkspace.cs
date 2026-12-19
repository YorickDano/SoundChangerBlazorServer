using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;

namespace SoundChanger.Tests.Testing.Fixtures;

/// <summary>
/// Composite test fixture owning a <see cref="TestDirectory"/>, <see cref="Core.Tenancy.UserWorkspace"/>,
/// <see cref="FakeYoutubeDownloader"/>, and optional <see cref="AudioJobScheduler"/>, ensuring
/// deterministic cleanup of all resources.
/// </summary>
internal sealed class TestWorkspace : IDisposable
{
    private readonly AudioJobScheduler? _ownedScheduler;

    public TestWorkspace(
        string? workspaceKey = null,
        AudioLimitsOptions? limits = null,
        FakeYoutubeDownloader? downloader = null,
        FakeTimeProvider? clock = null,
        AudioJobScheduler? jobScheduler = null,
        bool ownsScheduler = false)
    {
        Directory = new TestDirectory();
        Clock = clock ?? TestClock.Create();
        Downloader = downloader ?? new FakeYoutubeDownloader();
        var effectiveLimits = limits ?? new AudioLimitsOptions();
        if (jobScheduler is null)
        {
            jobScheduler = new AudioJobScheduler(effectiveLimits);
            _ownedScheduler = jobScheduler;
        }
        else if (ownsScheduler)
        {
            _ownedScheduler = jobScheduler;
        }

        UserWorkspace = new UserWorkspace(
            workspaceKey ?? SoundChanger.Core.Tenancy.WorkspaceKey.CreateGuest(),
            Directory.RootPath,
            Downloader,
            jobScheduler,
            Clock,
            effectiveLimits);
    }

    public TestDirectory Directory { get; }

    public FakeTimeProvider Clock { get; }

    public FakeYoutubeDownloader Downloader { get; }

    public UserWorkspace UserWorkspace { get; }

    public IAudioService AudioService => UserWorkspace.AudioService;

    public string WorkspaceKey => UserWorkspace.WorkspaceKey;

    public string RootPath => UserWorkspace.RootPath;

    public string[] Files => System.IO.Directory.Exists(RootPath)
        ? System.IO.Directory.GetFiles(RootPath)
        : [];

    public AudioFile AddWaveTrack(
        string name = "source.wav",
        double seconds = 1.5,
        string? videoId = null,
        string? title = null,
        bool populateDuration = false)
    {
        var path = AudioTestFiles.WriteWave(RootPath, name, seconds);
        var file = AudioFile.FromFilePath(path, RootPath);
        if (videoId is not null)
        {
            file.VideoId = videoId;
        }

        if (title is not null)
        {
            file.Title = title;
        }

        if (populateDuration)
        {
            file.Duration = TimeSpan.FromSeconds(seconds);
        }

        AudioService.AddTrack(file);
        return file;
    }

    public AudioFile AddMp3StubTrack(string name = "ready.mp3", int? sizeBytes = null, string? videoId = null)
    {
        var path = AudioTestFiles.WriteMp3Stub(RootPath, name, sizeBytes);
        var file = AudioFile.FromFilePath(path, RootPath);
        if (videoId is not null)
        {
            file.VideoId = videoId;
        }

        AudioService.AddTrack(file);
        return file;
    }

    public AudioFile AddMetadataTrack(
        string fileNameWithoutExtension = "song",
        string extension = ".wav",
        long sizeBytes = 0,
        bool isProcessed = false,
        string? videoId = null)
    {
        var file = TestAudioData.Metadata(
            fileNameWithoutExtension: fileNameWithoutExtension,
            extension: extension,
            sizeBytes: sizeBytes,
            isProcessed: isProcessed,
            videoId: videoId);
        AudioService.AddTrack(file);
        return file;
    }

    public void Dispose()
    {
        UserWorkspace.Close();
        _ownedScheduler?.Dispose();
        Directory.Dispose();
    }
}
