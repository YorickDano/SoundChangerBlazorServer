using SoundChanger.Core.Options;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

public class ClearServiceTests
{
    [Fact]
    public async Task ClearFiles_DeletesTopLevelFilesAndWorkspaceSubdirectories()
    {
        using var temp = new TempDirectory();
        var topLevelFile = temp.File("legacy.mp3");
        File.WriteAllText(topLevelFile, "legacy");

        var workspaceDir = Path.Combine(temp.Path, "g_testworkspace12345");
        Directory.CreateDirectory(workspaceDir);
        var nestedFile = Path.Combine(workspaceDir, "track.wav");
        File.WriteAllText(nestedFile, "nested");

        var service = new ClearService(new AudioStorageOptions { RootPath = temp.Path });
        await service.ClearFiles();

        Assert.True(Directory.Exists(temp.Path));
        Assert.False(File.Exists(topLevelFile));
        Assert.False(Directory.Exists(workspaceDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }
}
