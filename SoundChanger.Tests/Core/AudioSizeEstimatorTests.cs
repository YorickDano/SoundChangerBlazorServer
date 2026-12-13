using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioSizeEstimatorTests
{
    [Fact]
    public void EnsureOutputSizeAllowed_RejectsWavExceedingRiffCeiling()
    {
        var oversizedBytes = AudioSizeEstimator.MaxSafeWavBytes + 1;

        Assert.Throws<AudioLimitExceededException>(() =>
            AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.Wav));

        // MP3 has no 4 GiB RIFF header limit.
        AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.Mp3);
        AudioSizeEstimator.EnsureOutputSizeAllowed(AudioSizeEstimator.MaxSafeWavBytes, AudioOutputFormat.Wav);
    }

    [Fact]
    public void EstimateBytes_UsesExplicitSampleRateAndChannelsForWav()
    {
        var duration = TimeSpan.FromSeconds(10);

        var defaultStereo48k = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Wav);
        var surround96k = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Wav,
            sampleRateHz: 96_000,
            channels: 6);

        Assert.Equal(10L * 48_000 * 2 * 2 + 44, defaultStereo48k);
        Assert.Equal(10L * 96_000 * 6 * 2 + 44, surround96k);
    }
}
