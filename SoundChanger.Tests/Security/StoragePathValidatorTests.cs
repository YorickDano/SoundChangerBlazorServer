using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class StoragePathValidatorTests
{
    [Fact]
    public void ValidateAudioPath_AllowsIsolatedAudioSubdirectory()
    {
        using var dir = new TestDirectory();
        var contentRoot = dir.RootPath;
        var audioPath = Path.Combine(contentRoot, "App_Data", "Audio");
        var dbPath = Path.Combine(contentRoot, "App_Data", "youtube-cache.db");
        var keysPath = Path.Combine(contentRoot, "DataProtectionKeys");

        var ex = Record.Exception(() =>
            StoragePathValidator.ValidateAudioPath(audioPath, contentRoot, dbPath, keysPath));

        Assert.Null(ex);
    }

    [Fact]
    public void ValidateAudioPath_ThrowsWhenAudioPathEnclosesDatabase()
    {
        using var dir = new TestDirectory();
        var contentRoot = dir.RootPath;
        var audioPath = Path.Combine(contentRoot, "App_Data");
        var dbPath = Path.Combine(contentRoot, "App_Data", "youtube-cache.db");
        var keysPath = Path.Combine(contentRoot, "DataProtectionKeys");

        Assert.Throws<InvalidOperationException>(() =>
            StoragePathValidator.ValidateAudioPath(audioPath, contentRoot, dbPath, keysPath));
    }

    [Fact]
    public void ValidateAudioPath_ThrowsWhenAudioPathEqualsOrEnclosesContentRoot()
    {
        using var dir = new TestDirectory();
        var contentRoot = dir.SubDirectory("app");
        var dbPath = Path.Combine(contentRoot, "App_Data", "youtube-cache.db");
        var keysPath = Path.Combine(contentRoot, "DataProtectionKeys");

        Assert.Throws<InvalidOperationException>(() =>
            StoragePathValidator.ValidateAudioPath(contentRoot, contentRoot, dbPath, keysPath));

        Assert.Throws<InvalidOperationException>(() =>
            StoragePathValidator.ValidateAudioPath(dir.RootPath, contentRoot, dbPath, keysPath));
    }

    [Fact]
    public void ValidateAudioPath_ThrowsWhenAudioPathEqualsOrEnclosesDataProtectionKeys()
    {
        using var dir = new TestDirectory();
        var contentRoot = dir.RootPath;
        var dbPath = Path.Combine(contentRoot, "App_Data", "youtube-cache.db");
        var keysPath = Path.Combine(contentRoot, "DataProtectionKeys");

        Assert.Throws<InvalidOperationException>(() =>
            StoragePathValidator.ValidateAudioPath(keysPath, contentRoot, dbPath, keysPath));
    }
}
