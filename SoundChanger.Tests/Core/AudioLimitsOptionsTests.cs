using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioLimitsOptionsTests
{
    [Theory]
    [InlineData(nameof(AudioLimitsOptions.GuestQuotaMegabytes), "0")]
    [InlineData(nameof(AudioLimitsOptions.UserQuotaMegabytes), "-1")]
    [InlineData(nameof(AudioLimitsOptions.MaxTrackDurationMinutes), "-5")]
    [InlineData(nameof(AudioLimitsOptions.MaxUploadMegabytes), "0")]
    [InlineData(nameof(AudioLimitsOptions.MaxConcurrentDownloads), "0")]
    [InlineData(nameof(AudioLimitsOptions.MaxQueuedJobs), "-1")]
    [InlineData(nameof(AudioLimitsOptions.MaxDownloadMegabytes), "0")]
    [InlineData(nameof(AudioLimitsOptions.MaxGlobalStorageMegabytes), "-10")]
    [InlineData(nameof(AudioLimitsOptions.DownloadTimeoutSeconds), "0")]
    [InlineData(nameof(AudioLimitsOptions.ProcessingTimeoutSeconds), "-1")]
    [InlineData(nameof(AudioLimitsOptions.UnreferencedFileTtlMinutes), "0")]
    [InlineData(nameof(AudioLimitsOptions.StorageCleanupIntervalMinutes), "0")]
    [InlineData(nameof(AudioLimitsOptions.MaxQueuedPeakJobs), "-1")]
    [InlineData(nameof(AudioLimitsOptions.MaxConcurrentPeakJobs), "-1")]
    [InlineData(nameof(AudioLimitsOptions.MaxGuestStoragePercent), "0")]
    [InlineData(nameof(AudioLimitsOptions.MaxUserStoragePercent), "101")]
    public void AudioLimitsOptions_OutOfRange_FailsValidation(string key, string value)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{AudioLimitsOptions.SectionName}:{key}"] = value
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<AudioLimitsOptions>()
            .Bind(config.GetSection(AudioLimitsOptions.SectionName))
            .ValidateDataAnnotations();

        using var sp = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
            sp.GetRequiredService<IOptions<AudioLimitsOptions>>().Value);
    }

    [Fact]
    public void AudioLimitsOptions_DefaultValues_PassValidation()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddOptions<AudioLimitsOptions>()
            .Bind(config.GetSection(AudioLimitsOptions.SectionName))
            .ValidateDataAnnotations();

        using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<IOptions<AudioLimitsOptions>>().Value;
        Assert.True(options.GuestQuotaBytes > 0);
    }

    [Fact]
    public void EffectiveMaxConcurrentPeakJobs_ZeroMeansQuarterOfCpusAtLeastOne()
    {
        var defaultOptions = new AudioLimitsOptions { MaxConcurrentPeakJobs = 0 };
        Assert.Equal(Math.Max(1, Environment.ProcessorCount / 4), defaultOptions.EffectiveMaxConcurrentPeakJobs);

        var explicitOptions = new AudioLimitsOptions { MaxConcurrentPeakJobs = 3 };
        Assert.Equal(3, explicitOptions.EffectiveMaxConcurrentPeakJobs);
    }
}
