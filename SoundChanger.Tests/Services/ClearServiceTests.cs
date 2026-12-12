using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class ClearServiceTests
{
    [Fact]
    public async Task ClearFiles_DeletesTopLevelFilesAndWorkspaceSubdirectories()
    {
        using var dir = new TestDirectory();
        var topLevelFile = dir.WriteText("legacy.mp3", "legacy");
        var workspaceDir = dir.SubDirectory("g_testworkspace12345");
        File.WriteAllText(Path.Combine(workspaceDir, "track.wav"), "nested");

        var service = new ClearService(new AudioStorageOptions { RootPath = dir.Path });
        await service.ClearFiles();

        Assert.True(Directory.Exists(dir.Path));
        Assert.False(File.Exists(topLevelFile));
        Assert.False(Directory.Exists(workspaceDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }
}
