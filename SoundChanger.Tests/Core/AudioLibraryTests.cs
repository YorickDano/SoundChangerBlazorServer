using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioLibraryTests
{
    [Fact]
    public void Add_DuplicatePath_ReturnsExisting()
    {
        using var dir = new TestDirectory();
        var notifications = 0;
        var library = new AudioLibrary(TestClock.Create(), () => notifications++);

        var first = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "song",
            Extension = ".wav",
            Title = "Song"
        });

        var duplicate = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "song",
            Extension = ".wav",
            Title = "Duplicate"
        });

        Assert.Same(first, duplicate);
        Assert.Equal(1, notifications);
        Assert.Single(library.GetTracks());
    }

    [Fact]
    public void Find_NonNormalizedPath_MatchesSameTrack()
    {
        using var dir = new TestDirectory();
        var sub = dir.SubDirectory("sub");
        var library = new AudioLibrary(TestClock.Create());

        var first = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "track",
            Extension = ".mp3"
        });

        // Path with '..' segment resolves to the same normalized path.
        var relativeParent = library.Add(new AudioFile
        {
            DirectoryPath = Path.Combine(sub, ".."),
            FileNameWithoutExtension = "track",
            Extension = ".mp3"
        });
        Assert.Same(first, relativeParent);

        if (OperatingSystem.IsWindows())
        {
            var altCase = library.Add(new AudioFile
            {
                DirectoryPath = dir.RootPath,
                FileNameWithoutExtension = "TRACK",
                Extension = ".MP3"
            });
            Assert.Same(first, altCase);
        }
    }

    [Fact]
    public void Remove_Parent_RemovesChildrenKeepsSharedPath()
    {
        using var dir = new TestDirectory();
        var library = new AudioLibrary(TestClock.Create());

        var parent = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "parent",
            Extension = ".wav",
            Kind = AudioFileKind.Original
        });
        var child = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "parent",
            Extension = ".mp3",
            Kind = AudioFileKind.Converted,
            ParentId = parent.Id
        });
        var unrelated = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "other",
            Extension = ".wav",
            Kind = AudioFileKind.Original
        });

        var removedPaths = library.Remove(parent.Id);

        Assert.Contains(parent.FullPath, removedPaths);
        Assert.Contains(child.FullPath, removedPaths);
        Assert.DoesNotContain(unrelated.FullPath, removedPaths);
        Assert.Null(library.TryGetById(parent.Id));
        Assert.Null(library.TryGetById(child.Id));
        Assert.NotNull(library.TryGetById(unrelated.Id));
        Assert.Contains(Path.GetFullPath(unrelated.FullPath), library.GetReferencedPaths());
    }

    [Fact]
    public void RemoveStale_SameCollectionAsRemove()
    {
        using var dir = new TestDirectory();
        var library = new AudioLibrary(TestClock.Create());

        var parent = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "stale",
            Extension = ".mp3",
            Kind = AudioFileKind.Original,
            RetainedSourceInfo = new AudioMediaInfo(TimeSpan.FromSeconds(5), 44100, 2)
        });
        var child = library.Add(new AudioFile
        {
            DirectoryPath = dir.RootPath,
            FileNameWithoutExtension = "stale-conv",
            Extension = ".mp3",
            Kind = AudioFileKind.Converted,
            ParentId = parent.Id
        });

        IReadOnlyList<string>? notifiedPaths = null;
        var removed = library.RemoveStale(parent.Id, beforeNotify: paths => notifiedPaths = paths);

        Assert.True(removed);
        Assert.NotNull(notifiedPaths);
        Assert.DoesNotContain(parent.FullPath, notifiedPaths);
        Assert.Contains(parent.RetainedSourcePath!, notifiedPaths);
        Assert.Contains(child.FullPath, notifiedPaths);
        Assert.Empty(library.Snapshot());
    }
}
