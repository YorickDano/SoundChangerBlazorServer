using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class FileUtilsTests
{
    [Fact]
    public async Task GetAllFilesContains_ReturnsMatchingFiles()
    {
        using var dir = new TestDirectory();
        dir.WriteText("Track Cutter 1.mp3", string.Empty);
        dir.WriteText("Track Cutter 2.wav", string.Empty);
        dir.WriteText("unrelated.mp3", string.Empty);

        var files = await FileUtils.GetAllFilesContains(dir.Path, "Cutter");

        Assert.Equal(2, files.Count);
        Assert.All(files, path => Assert.Contains("Cutter", path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetAllFilesContains_RejectsMissingDirectory()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            FileUtils.GetAllFilesContains(missingPath, "anything"));
    }
}
