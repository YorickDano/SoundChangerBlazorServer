using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Core;

public class WorkspaceLimitsTests
{
    [Fact]
    public void EnsureCapacity_ThrowsWhenWriteWouldExceedGuestQuota()
    {
        using var temp = new TempDirectory();
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 1 });
        File.WriteAllBytes(temp.File("existing.mp3"), new byte[600 * 1024]);

        Assert.Equal(600 * 1024, workspace.GetUsedBytes());
        workspace.EnsureCapacity(300 * 1024);

        var ex = Assert.Throws<AudioLimitExceededException>(() => workspace.EnsureCapacity(500 * 1024));
        Assert.Contains("storage limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QuotaBytes_UsesUserQuotaForSignedInWorkspaces()
    {
        using var temp = new TempDirectory();
        var limits = new AudioLimitsOptions { GuestQuotaMegabytes = 1, UserQuotaMegabytes = 3 };

        using var guest = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.File("g"), new NullYoutubeDownloader(), limits: limits);
        using var user = new UserWorkspace(WorkspaceKey.ForUser("google:1"), temp.File("u"), new NullYoutubeDownloader(), limits: limits);

        Assert.Equal(1L * 1024 * 1024, guest.QuotaBytes);
        Assert.Equal(3L * 1024 * 1024, user.QuotaBytes);
    }

    [Fact]
    public async Task ChangeSound_RejectsOutputLongerThanLimit()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 1.5);
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { MaxOutputDurationMinutes = 0.1 });
        var service = workspace.AudioService;
        service.AddAudio(AudioFile.Init(wavePath, temp.Path));
        var sourceId = service.GetCurrentFile().Id;

        // 1.5 s at 0.1x tempo renders 15 s, over the 6 s limit.
        var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() => service.ChangeSound(
            sourceId,
            new AudioFileChangeSettings { Tempo = 0.1, OutputFormat = AudioOutputFormat.Wav }));

        Assert.Contains("min", ex.Message, StringComparison.Ordinal);
        Assert.Single(service.GetList());
        Assert.Single(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task ChangeSound_RejectsWhenEstimatedOutputExceedsQuota()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 1.5);
        // Source is ~265 KB (32-bit float mono); a 1.5 s 16-bit mono WAV render is ~132 KB (~397 KB total).
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 0.35 });
        var service = workspace.AudioService;
        service.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await Assert.ThrowsAsync<AudioLimitExceededException>(() => service.ChangeSound(
            service.GetCurrentFile().Id,
            new AudioFileChangeSettings { OutputFormat = AudioOutputFormat.Wav },
            TestContext.Current.CancellationToken));

        Assert.Single(service.GetList());
        Assert.Single(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Upload_RejectsFilesLargerThanUploadLimit()
    {
        using var temp = new TempDirectory();
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { MaxUploadMegabytes = 0.001 });
        var uploads = new AudioUploadService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(new FakeBrowserFile("big.mp3", new byte[4096])));

        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Upload_RejectsFilesOverRemainingQuota()
    {
        using var temp = new TempDirectory();
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 0.01 });
        File.WriteAllBytes(temp.File("existing.mp3"), new byte[8 * 1024]);
        var uploads = new AudioUploadService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(new FakeBrowserFile("song.mp3", new byte[4 * 1024])));

        Assert.Single(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Upload_RejectsAndDeletesTracksLongerThanLimit()
    {
        using var temp = new TempDirectory();
        using var source = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(source.Path, "long.wav", seconds: 1.5);
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { MaxTrackDurationMinutes = 0.01 });
        var uploads = new AudioUploadService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(new FakeBrowserFile("long.wav", File.ReadAllBytes(wavePath))));

        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Upload_AcceptsFileWithinLimitsAndRecordsDuration()
    {
        using var temp = new TempDirectory();
        using var source = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(source.Path, "short.wav", seconds: 1.5);
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions());
        var uploads = new AudioUploadService(workspace);

        var stored = await uploads.ReadAsync(new FakeBrowserFile("short.wav", File.ReadAllBytes(wavePath)));

        Assert.True(File.Exists(stored.FilePath));
        Assert.InRange(stored.Duration.TotalSeconds, 1.4, 1.6);
        Assert.True(stored.SampleRate > 0);
        Assert.True(stored.Channels > 0);
    }

    [Fact]
    public void AudioLimitsOptions_Validate_RejectsInvalidValues()
    {
        new AudioLimitsOptions().Validate();

        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { GuestQuotaMegabytes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxTrackDurationMinutes = -5 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxUploadMegabytes = double.PositiveInfinity }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxConcurrentDownloads = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxQueuedJobs = -1 }.Validate());
    }

    [Fact]
    public void AudioSizeEstimator_UsesExplicitSampleRateAndChannelsForWav()
    {
        var duration = TimeSpan.FromSeconds(10);

        var defaultStereo48k = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Wav);
        var surround96k = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Wav,
            sampleRate: 96_000,
            channels: 6);

        Assert.Equal(10L * 48_000 * 2 * 2 + 44, defaultStereo48k);
        Assert.Equal(10L * 96_000 * 6 * 2 + 44, surround96k);
    }

    [Fact]
    public void ReserveCapacity_PreventsConcurrentWritesFromExceedingQuota()
    {
        using var temp = new TempDirectory();
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 1 });

        using var first = workspace.ReserveCapacity(700 * 1024);
        Assert.Equal(1024 * 1024, first.RemainingBytes);

        // A second concurrent reservation sees the first one before any bytes hit disk.
        Assert.Throws<AudioLimitExceededException>(() => workspace.ReserveCapacity(400 * 1024));

        first.Dispose();

        // Capacity is freed once the reservation is disposed.
        using var second = workspace.ReserveCapacity(400 * 1024);
        Assert.Equal(1024 * 1024, second.RemainingBytes);
    }

    [Fact]
    public async Task Upload_RejectsUnreadableAudioAndDeletesFile()
    {
        using var temp = new TempDirectory();
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions());
        var uploads = new AudioUploadService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(new FakeBrowserFile("corrupt.wav", new byte[128])));

        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Upload_NonMp3Wav_RejectsTooLongTrackBeforeQueueingConversion()
    {
        using var temp = new TempDirectory();
        using var source = new TempDirectory();
        // Valid AIFF routes through the non-MP3/WAV conversion path while probing natively via NAudio.
        var aiffPath = AudioTestData.CreateAiff(source.Path, "long.aiff", seconds: 1.5);
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        });
        // Occupy the single processing slot so queueing would throw AudioJobRejectedException.
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task);

        try
        {
            using var workspace = new UserWorkspace(
                WorkspaceKey.CreateGuest(),
                temp.Path,
                new NullYoutubeDownloader(),
                limits: new AudioLimitsOptions { MaxTrackDurationMinutes = 0.01 },
                jobScheduler: scheduler);
            var uploads = new AudioUploadService(workspace);

            // Rejected as TrackTooLong BEFORE hitting the full processing queue.
            var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
                uploads.ReadAsync(
                    new FakeBrowserFile("long.aiff", File.ReadAllBytes(aiffPath)),
                    TestContext.Current.CancellationToken));

            Assert.Contains("min", ex.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(temp.Path));
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }

    [Fact]
    public async Task Cutter_AllowsShortClipOfLongerTrackWithinQuotaAndFiresStorageChanged()
    {
        using var temp = new TempDirectory();
        // 3.0s WAV (~529 KB). A 0.5s WAV clip is only ~88 KB.
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 3.0);
        // Quota 700 KB: source (~529 KB) + 0.5s clip (~88 KB) fits, whereas estimating
        // full source duration (529 + 529 > 700 KB) would have falsely rejected it.
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 0.7 });
        var storageNotifications = 0;
        workspace.StorageChanged += () => Interlocked.Increment(ref storageNotifications);

        var source = AudioFile.Init(wavePath, temp.Path);
        source.Duration = TimeSpan.FromSeconds(3.0);
        var cutter = new CutterService(workspace);

        var cut = await cutter.CutAsync(source, new AudioCutSettings
        {
            StartSeconds = 0.5,
            EndSeconds = 1.0,
            Mode = AudioCutMode.KeepSelection,
            OutputFormat = AudioOutputFormat.Wav
        });

        Assert.True(File.Exists(cut.FilePath));
        Assert.InRange(cut.Duration.TotalSeconds, 0.4, 0.6);
        Assert.True(storageNotifications >= 1);

        var beforeDelete = storageNotifications;
        Assert.True(await cutter.DeleteCutAsync(cut));
        Assert.True(storageNotifications > beforeDelete);
    }

    [Fact]
    public async Task Cutter_RejectsCutExceedingQuotaWithoutLeavingFileBehind()
    {
        using var temp = new TempDirectory();
        var wavePath = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 1.5);
        // Source is ~265 KB (32-bit float mono); a 1.0s 16-bit mono WAV cut (~88 KB) pushes total (~353 KB) past 307 KB quota.
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 0.30 });
        var source = AudioFile.Init(wavePath, temp.Path);
        source.Duration = TimeSpan.FromSeconds(1.5);
        var cutter = new CutterService(workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            cutter.CutAsync(
                source,
                new AudioCutSettings
                {
                    StartSeconds = 0.0,
                    EndSeconds = 1.0,
                    Mode = AudioCutMode.KeepSelection,
                    OutputFormat = AudioOutputFormat.Wav
                },
                TestContext.Current.CancellationToken));

        Assert.Single(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task LoadAudio_DeletesDownloadedFileWhenActualSizeExceedsQuota()
    {
        using var temp = new TempDirectory();
        // Quota 12 MB so the 10 MB DownloadReserveBytes pre-check passes, then the
        // downloader writes a 13 MB file that triggers post-download quota cleanup.
        var oversizedDownloader = new OversizedFileDownloader(13 * 1024 * 1024);
        using var workspace = new UserWorkspace(
            WorkspaceKey.CreateGuest(),
            temp.Path,
            oversizedDownloader,
            limits: new AudioLimitsOptions { GuestQuotaMegabytes = 12 });

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            workspace.AudioService.LoadAudio("dQw4w9WgXcQ"));

        Assert.Empty(Directory.GetFiles(temp.Path));
        Assert.Empty(workspace.AudioService.GetList());
    }

    private sealed class OversizedFileDownloader(int fileSizeBytes) : IYoutubeDownloader
    {
        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId,
            string outputDirectory,
            CancellationToken cancellationToken = default)
        {
            var path = Path.Combine(outputDirectory, $"{videoId}.mp3");
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(fileSizeBytes);
            }

            return Task.FromResult((new YoutubeVideo { Id = videoId, Title = "Big Track" }, path));
        }

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IEnumerable<YoutubeVideo>>([]);

        public Task<YoutubePlaylist> GetPlaylistAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }

    private static UserWorkspace CreateWorkspace(TempDirectory temp, AudioLimitsOptions limits) =>
        new(WorkspaceKey.CreateGuest(), temp.Path, new NullYoutubeDownloader(), limits: limits);

    private sealed class FakeBrowserFile(string name, byte[] content) : IBrowserFile
    {
        public string Name => name;

        public DateTimeOffset LastModified => DateTimeOffset.UtcNow;

        public long Size => content.Length;

        public string ContentType => "audio/mpeg";

        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            if (Size > maxAllowedSize)
            {
                throw new IOException($"Supplied file with size {Size} bytes exceeds the maximum of {maxAllowedSize} bytes.");
            }

            return new MemoryStream(content, writable: false);
        }
    }
}
