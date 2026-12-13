using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioFileTests
{
    [Fact]
    public void Paths_CombineRootAndFileName()
    {
        var root = Path.Combine(Path.GetTempPath(), "audio");
        var file = new AudioFile
        {
            DirectoryPath = root,
            FileNameWithoutExtension = "my song",
            Extension = ".mp3"
        };

        Assert.Equal(Path.Combine(root, "my song.mp3"), file.FullPath);
        Assert.Equal("my song.mp3", file.FileName);
        Assert.Equal("/media/my%20song.mp3", file.AudioUrl);
    }

    [Fact]
    public void IsMp3_IsCaseInsensitive()
    {
        Assert.True(new AudioFile { Extension = ".MP3" }.IsMp3);
        Assert.False(new AudioFile { Extension = ".wav" }.IsMp3);
    }

    [Fact]
    public void Clone_CopiesMetadataWithoutId()
    {
        var source = new AudioFile
        {
            Id = 7,
            FileNameWithoutExtension = "source",
            Title = "Source title",
            Extension = ".wav",
            VideoId = "video",
            ThumbnailUrl = "image",
            Author = "author",
            DirectoryPath = @"C:\audio",
            Tempo = 1.2,
            Pitch = 0.8,
            Duration = TimeSpan.FromSeconds(12),
            SampleRateHz = 48_000,
            Channels = 2,
            SizeBytes = 1234,
            IsProcessed = true
        };

        var clone = source.Clone();

        Assert.Equal(0, clone.Id);
        Assert.Equal(source.FileNameWithoutExtension, clone.FileNameWithoutExtension);
        Assert.Equal(source.Title, clone.Title);
        Assert.Equal(source.Extension, clone.Extension);
        Assert.Equal(source.VideoId, clone.VideoId);
        Assert.Equal(source.ThumbnailUrl, clone.ThumbnailUrl);
        Assert.Equal(source.Author, clone.Author);
        Assert.Equal(source.DirectoryPath, clone.DirectoryPath);
        Assert.Equal(source.Tempo, clone.Tempo);
        Assert.Equal(source.Pitch, clone.Pitch);
        Assert.Equal(source.Duration, clone.Duration);
        Assert.Equal(source.SampleRateHz, clone.SampleRateHz);
        Assert.Equal(source.Channels, clone.Channels);
        Assert.Equal(source.SizeBytes, clone.SizeBytes);
        Assert.Equal(source.IsProcessed, clone.IsProcessed);
    }

    [Fact]
    public void FromFilePath_PopulatesNameTitleAndExtension()
    {
        var root = Path.Combine(Path.GetTempPath(), "audio");
        var fullPath = Path.Combine(root, "Track Name.MP3");
        var file = AudioFile.FromFilePath(fullPath, root);

        Assert.Equal("Track Name", file.FileNameWithoutExtension);
        Assert.Equal("Track Name", file.Title);
        Assert.Equal(".mp3", file.Extension);
        Assert.Equal(root, file.DirectoryPath);
    }
}
