using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class DiskSpaceTests
{
    [Fact]
    public void TryGetAvailableFreeSpace_ReturnsVolumeOfNestedDirectory_OnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Requires Linux /dev/shm.");
        }

        var root = Path.Combine("/dev/shm", $"sc-{Guid.NewGuid():N}");
        try
        {
            var nested = Directory.CreateDirectory(Path.Combine(root, "a", "b"));
            var available = DiskSpace.TryGetAvailableFreeSpace(nested.FullName);
            Assert.NotNull(available);
            var expected = new DriveInfo("/dev/shm").AvailableFreeSpace;
            Assert.InRange(Math.Abs(available.Value - expected), 0, ByteSize.BytesPerMegabyte);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryGetAvailableFreeSpace_ExistingDirectoryReturnsUsableSize()
    {
        var free = DiskSpace.TryGetAvailableFreeSpace(Path.GetTempPath());
        Assert.NotNull(free);
        Assert.True(free >= 0);
    }

    [Fact]
    public void TryGetAvailableFreeSpace_MissingDirectory_ReturnsNull() =>
        Assert.Null(DiskSpace.TryGetAvailableFreeSpace(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
}
