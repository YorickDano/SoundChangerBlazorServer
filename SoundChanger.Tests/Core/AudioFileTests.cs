using SoundChanger.Core.Models;

namespace SoundChanger.Tests.Core;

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
    public void ArtworkUrl_PrefersCoverOverThumbnailUrl()
    {
        var cover = new CoverArt([1, 2, 3]);
        var withCover = new AudioFile { ThumbnailUrl = "image", Cover = cover };

        Assert.Equal("/media/covers/" + cover.Id, withCover.ArtworkUrl);
        Assert.Equal("image", (withCover with { Cover = null }).ArtworkUrl);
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
