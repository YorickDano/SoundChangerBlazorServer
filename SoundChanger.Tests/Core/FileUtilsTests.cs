using SoundChanger.Core.Utils;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class FileUtilsTests
{
    [Fact]
    public async Task GetAllFilesContains_ReturnsMatchingFiles()
    {
        using var temp = new TempDirectory();
        await File.WriteAllTextAsync(temp.File("Track Cutter 1.mp3"), "");
        await File.WriteAllTextAsync(temp.File("Track Cutter 2.wav"), "");
        await File.WriteAllTextAsync(temp.File("unrelated.mp3"), "");

        var files = await FileUtils.GetAllFilesContains(temp.Path, "Cutter");

        Assert.Equal(2, files.Count);
        Assert.All(files, path => Assert.Contains("Cutter", path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetAllFilesContains_RejectsMissingDirectory()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            FileUtils.GetAllFilesContains(@"C:\does-not-exist", "anything"));
    }
}
