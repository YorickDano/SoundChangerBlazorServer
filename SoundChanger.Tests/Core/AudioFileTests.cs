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
            WWWRootPath = root,
            FileName = "my song",
            Extension = ".mp3"
        };

        Assert.Equal(Path.Combine(root, "my song.mp3"), file.FilePath);
        Assert.Equal("my song.mp3", file.AudioPath);
        Assert.Equal("/media/my%20song.mp3", file.AudioUrl);
    }

    [Fact]
    public void IsMp3_IsCaseInsensitive()
    {
        Assert.True(new AudioFile { Extension = ".MP3" }.IsMp3);
        Assert.False(new AudioFile { Extension = ".wav" }.IsMp3);
    }

    [Fact]
    public void CopyTo_CopiesMetadata()
    {
        var source = new AudioFile
        {
            Id = 7,
            FileName = "source",
            Title = "Source title",
            Extension = ".wav",
            VideoId = "video",
            ImageUrl = "image",
            Author = "author",
            Created = true,
            WWWRootPath = @"C:\audio",
            Tempo = 1.2,
            Pitch = 0.8,
            Rate = 0.9,
            Duration = TimeSpan.FromSeconds(12),
            Size = 1234,
            IsChanged = true
        };
        var target = new AudioFile();

        source.CopyTo(target);

        Assert.Equal(source.FileName, target.FileName);
        Assert.Equal(source.Title, target.Title);
        Assert.Equal(source.Extension, target.Extension);
        Assert.Equal(source.VideoId, target.VideoId);
        Assert.Equal(source.ImageUrl, target.ImageUrl);
        Assert.Equal(source.Author, target.Author);
        Assert.Equal(source.Created, target.Created);
        Assert.Equal(source.WWWRootPath, target.WWWRootPath);
        Assert.Equal(source.Tempo, target.Tempo);
        Assert.Equal(source.Pitch, target.Pitch);
        Assert.Equal(source.Rate, target.Rate);
        Assert.Equal(source.Duration, target.Duration);
        Assert.Equal(source.Size, target.Size);
        Assert.Equal(source.IsChanged, target.IsChanged);
    }

    [Fact]
    public void Init_FromPath_PopulatesNameTitleAndExtension()
    {
        var root = Path.Combine(Path.GetTempPath(), "audio");
        var fullPath = Path.Combine(root, "Track Name.MP3");
        var file = AudioFile.Init(fullPath, root);

        Assert.Equal("Track Name", file.FileName);
        Assert.Equal("Track Name", file.Title);
        Assert.Equal(".mp3", file.Extension);
        Assert.Equal(root, file.WWWRootPath);
        Assert.True(file.Created);
    }
}
