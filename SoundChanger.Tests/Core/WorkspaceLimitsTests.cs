using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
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
        // Source is ~265 KB; a 1.5 s WAV render is estimated at ~288 KB.
        using var workspace = CreateWorkspace(temp, new AudioLimitsOptions { GuestQuotaMegabytes = 0.4 });
        var service = workspace.AudioService;
        service.AddAudio(AudioFile.Init(wavePath, temp.Path));

        await Assert.ThrowsAsync<AudioLimitExceededException>(() => service.ChangeSound(
            service.GetCurrentFile().Id,
            new AudioFileChangeSettings { OutputFormat = AudioOutputFormat.Wav }));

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
