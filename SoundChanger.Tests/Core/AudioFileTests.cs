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
        Assert.Equal("/media/my%20song.mp3/peaks", file.PeaksUrl);
    }

    [Fact]
    public void IsMp3_IsCaseInsensitive()
    {
        Assert.True(new AudioFile { Extension = ".MP3" }.IsMp3);
        Assert.False(new AudioFile { Extension = ".wav" }.IsMp3);
    }

    [Fact]
    public void IsProcessed_DerivesFromKind()
    {
        Assert.False(new AudioFile { Kind = AudioFileKind.Original }.IsProcessed);
        Assert.True(new AudioFile { Kind = AudioFileKind.Effect }.IsProcessed);
        Assert.True(new AudioFile { Kind = AudioFileKind.Cut }.IsProcessed);
        Assert.True(new AudioFile { Kind = AudioFileKind.Converted }.IsProcessed);
    }

    [Fact]
    public void WithExpression_CopiesMetadataImmutably()
    {
        var source = new AudioFile
        {
            Id = 7,
            FileNameWithoutExtension = "source",
            Title = "Source title",
            Extension = ".wav",
            VideoId = "video",
            ThumbnailUrl = "image",
            Cover = new CoverArt([1, 2, 3]),
            Author = "author",
            DirectoryPath = @"C:\audio",
            Kind = AudioFileKind.Effect,
            ParentId = 2,
            Tempo = 1.2,
            Pitch = 0.8,
            Duration = TimeSpan.FromSeconds(12),
            SampleRateHz = 48_000,
            Channels = 2,
            SizeBytes = 1234
        };

        var copy = source with { Id = 0 };

        Assert.Equal(0, copy.Id);
        Assert.Equal(7, source.Id);
        Assert.Equal(source.FileNameWithoutExtension, copy.FileNameWithoutExtension);
        Assert.Equal(source.Title, copy.Title);
        Assert.Equal(source.Extension, copy.Extension);
        Assert.Equal(source.VideoId, copy.VideoId);
        Assert.Equal(source.ThumbnailUrl, copy.ThumbnailUrl);
        Assert.Same(source.Cover, copy.Cover);
        Assert.Equal("/media/covers/" + source.Cover.Id, copy.ArtworkUrl);
        Assert.Equal("image", (copy with { Cover = null }).ArtworkUrl);
        Assert.Equal(source.Author, copy.Author);
        Assert.Equal(source.DirectoryPath, copy.DirectoryPath);
        Assert.Equal(source.Kind, copy.Kind);
        Assert.Equal(source.ParentId, copy.ParentId);
        Assert.Equal(source.Tempo, copy.Tempo);
        Assert.Equal(source.Pitch, copy.Pitch);
        Assert.Equal(source.Duration, copy.Duration);
        Assert.Equal(source.SampleRateHz, copy.SampleRateHz);
        Assert.Equal(source.Channels, copy.Channels);
        Assert.Equal(source.SizeBytes, copy.SizeBytes);
        Assert.True(copy.IsProcessed);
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
        Assert.Equal(AudioFileKind.Original, file.Kind);
    }
}
