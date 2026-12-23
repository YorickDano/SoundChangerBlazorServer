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
    }

    [Fact]
    public void EffectiveMaxConcurrentPeakJobs_ZeroMeansQuarterOfCpusAtLeastOne()
    {
        var defaultOptions = new AudioLimitsOptions { MaxConcurrentPeakJobs = 0 };
        Assert.Equal(Math.Max(1, Environment.ProcessorCount / 4), defaultOptions.EffectiveMaxConcurrentPeakJobs);

        var explicitOptions = new AudioLimitsOptions { MaxConcurrentPeakJobs = 3 };
        Assert.Equal(3, explicitOptions.EffectiveMaxConcurrentPeakJobs);
    }

    [Fact]
    public void Validate_NegativeMaxQueuedPeakJobs_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxQueuedPeakJobs = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxConcurrentPeakJobs = -1 }.Validate());
    }
}
