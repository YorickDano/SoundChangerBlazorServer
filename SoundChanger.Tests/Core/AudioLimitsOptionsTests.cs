using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioLimitsOptionsTests
{
    [Fact]
    public void Validate_RejectsInvalidValues()
    {
        new AudioLimitsOptions().Validate();

        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { GuestQuotaMegabytes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxTrackDurationMinutes = -5 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxUploadMegabytes = double.PositiveInfinity }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxConcurrentDownloads = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxQueuedJobs = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxDownloadMegabytes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxGlobalStorageMegabytes = -10 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { DownloadTimeoutSeconds = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { ProcessingTimeoutSeconds = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { UnreferencedFileTtlMinutes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { StorageCleanupIntervalMinutes = 0 }.Validate());

        var custom = new AudioLimitsOptions { ProcessingTimeoutSeconds = 900 };
        Assert.Equal(TimeSpan.FromSeconds(1800), custom.TempFileMaxAge);
    }
}
