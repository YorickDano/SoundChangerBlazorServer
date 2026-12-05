using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Enums;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class AudioServiceTests
{
    [Fact]
    public void AddAudio_AssignsIdsAndTracksCurrentFile()
    {
        using var temp = new TempDirectory();
        var service = CreateService(temp);

        service.AddAudio(new AudioFile { FileName = "one", Extension = ".wav", Size = 1024 });
        service.AddAudio(new AudioFile { FileName = "two", Extension = ".wav", Size = 2048 });

        Assert.True(service.Any());
        Assert.Equal(2, service.GetList().Count());
        Assert.Equal(2, service.GetCurrentFile().Id);
        Assert.Equal("two", service.GetCurrentFile().FileName);
        Assert.Equal(3, service.GetAllSize(SizeType.Kilobyte));
    }

    [Fact]
    public void Delete_RemovesFileAndFallsBackToPrevious()
    {
        using var temp = new TempDirectory();
        var first = new AudioFile { FileName = "one", Extension = ".wav" };
        var second = new AudioFile { FileName = "two", Extension = ".wav" };
        File.WriteAllText(temp.File("one.wav"), "one");
        File.WriteAllText(temp.File("two.wav"), "two");

        var service = CreateService(temp);
        service.AddAudio(first);
        service.AddAudio(second);

        service.Delete(second.Id);

        Assert.False(File.Exists(second.FilePath));
        Assert.Single(service.GetList());
        Assert.Same(first, service.GetCurrentFile());
    }

    [Fact]
    public void ReturnTo_UnknownId_Throws()
    {
        using var temp = new TempDirectory();
        var service = CreateService(temp);

        Assert.Throws<KeyNotFoundException>(() => service.ReturnTo(42));
    }

    [Fact]
    public async Task LoadAudio_AddsDownloadedFile()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path, "downloaded.wav");
        var downloader = new FakeYoutubeDownloader
        {
            Result = (new YoutubeVideo
            {
                Title = "Downloaded title",
                ChannelTitle = "Artist - Topic",
                ImgUrl = "https://example.test/image.jpg"
            }, path)
        };
        var service = CreateService(temp, downloader);

        var loaded = await service.LoadAudio("video-id", TestContext.Current.CancellationToken);

        Assert.True(loaded);
        Assert.Single(service.GetList());
        Assert.Equal("video-id", service.GetCurrentFile().VideoId);
        Assert.Equal("Downloaded title", service.GetCurrentFile().Title);
        Assert.Equal("Artist", service.GetCurrentFile().Author);
        Assert.Equal("https://example.test/image.jpg", service.GetCurrentFile().ImageUrl);
        Assert.True(service.GetCurrentFile().Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task LoadAudio_ReusesExistingTrack()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path, "downloaded.wav");
        var downloader = new FakeYoutubeDownloader
        {
            Result = (new YoutubeVideo { Title = "Downloaded" }, path)
        };
        var service = CreateService(temp, downloader);

        await service.LoadAudio("video-id", TestContext.Current.CancellationToken);
        await service.LoadAudio("video-id", TestContext.Current.CancellationToken);

        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Single(service.GetList());
    }

    [Fact]
    public async Task LoadAudio_ReturnsFalseWhenDownloadFails()
    {
        using var temp = new TempDirectory();
        var downloader = new FakeYoutubeDownloader
        {
            Result = (new YoutubeVideo(), string.Empty)
        };
        var service = CreateService(temp, downloader);

        Assert.False(await service.LoadAudio("missing", TestContext.Current.CancellationToken));
        Assert.Empty(service.GetList());
    }

    [Fact]
    public async Task ChangeSound_CreatesProcessedFile()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 1.5);
        var service = CreateService(temp);
        service.AddAudio(new AudioFile
        {
            FileName = "source",
            Title = "Source",
            Extension = ".wav",
            Size = new FileInfo(path).Length
        });

        await service.ChangeSound(new AudioFileChangeSettings
        {
            Tempo = 1.1,
            Pitch = 1.0,
            Volume = 1.0,
            Quality = 1.0,
            OutputFormat = AudioOutputFormat.Wav
        }, TestContext.Current.CancellationToken);

        Assert.Equal(2, service.GetList().Count());
        Assert.True(service.GetCurrentFile().IsChanged);
        Assert.Contains("T-1.1_P-1_V-1_Q-1_wav", service.GetCurrentFile().FileName);
        Assert.True(File.Exists(service.GetCurrentFile().FilePath));
    }

    [Fact]
    public void Delete_DoesNotReuseIdsForSubsequentFiles()
    {
        using var temp = new TempDirectory();
        var service = CreateService(temp);

        var first = new AudioFile { FileName = "one", Extension = ".wav" };
        var second = new AudioFile { FileName = "two", Extension = ".wav" };
        var third = new AudioFile { FileName = "three", Extension = ".wav" };

        service.AddAudio(first);
        service.AddAudio(second);
        service.Delete(second.Id);
        service.AddAudio(third);

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal(3, third.Id);
    }

    [Fact]
    public void CanReturnToPrevious_TracksPositionInHistory()
    {
        using var temp = new TempDirectory();
        var service = CreateService(temp);

        Assert.False(service.CanReturnToPrevious());

        service.AddAudio(new AudioFile { FileName = "one", Extension = ".wav" });
        Assert.False(service.CanReturnToPrevious());

        service.AddAudio(new AudioFile { FileName = "two", Extension = ".wav" });
        Assert.True(service.CanReturnToPrevious());

        service.ReturnToPrevious();
        Assert.False(service.CanReturnToPrevious());
    }

    private static AudioService CreateService(TempDirectory temp, IYoutubeDownloader? downloader = null) =>
        new(new AudioStorageOptions { RootPath = temp.Path },
            downloader ?? new FakeYoutubeDownloader());

    private sealed class FakeYoutubeDownloader : IYoutubeDownloader
    {
        public int DownloadCalls { get; private set; }
        public (YoutubeVideo Video, string Path) Result { get; set; } =
            (new YoutubeVideo(), string.Empty);

        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId,
            CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            return Task.FromResult(Result);
        }

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
            string query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IEnumerable<YoutubeVideo>>([]);

        public Task<YoutubePlaylist> GetPlaylistAsync(
            string query,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }
}
