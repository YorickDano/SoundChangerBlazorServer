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

        Assert.Throws<UserFacingException>(() =>
            AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.Wav));

        // MP3 has no 4 GiB RIFF header limit.
        AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.Mp3);
        AudioSizeEstimator.EnsureOutputSizeAllowed(AudioSizeEstimator.MaxSafeWavBytes, AudioOutputFormat.Wav);
    }

    [Fact]
    public void EstimateBytes_ClampsWavEstimateToInternalFormat()
    {
        var duration = TimeSpan.FromSeconds(10);

        var defaultStereo48k = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Wav);
        var surround96k = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Wav,
            sampleRateHz: 96_000,
            channels: 6);
        var mono22k = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Wav,
            sampleRateHz: 22_050,
            channels: 1);

        Assert.Equal(10L * 48_000 * 2 * 2 + 44, defaultStereo48k);
        Assert.Equal(10L * 48_000 * 2 * 2 + 44, surround96k);
        Assert.Equal(10L * 22_050 * 1 * 2 + 44, mono22k);
    }

    [Fact]
    public void EstimateBytes_SnapsReducedQualityToMpegSampleRateWithoutUnderestimating()
    {
        var duration = TimeSpan.FromSeconds(10);

        // 44100 * 0.7 = 30870 Hz, which AudioProcessor snaps UP to 32000 Hz.
        var estimated = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Wav,
            quality: 0.7,
            sampleRateHz: 44_100,
            channels: 2);

        Assert.Equal(10L * 32_000 * 2 * 2 + 44, estimated);
    }

    [Fact]
    public void EstimateBytes_Mp3WithReducedSampleRate_UsesEffectiveBitrate()
    {
        var duration = TimeSpan.FromSeconds(10);

        // 44100 Hz at Quality 0.5 -> 22050 Hz -> MPEG-2 cap of 160 kbps (not 320 kbps).
        var halfQuality = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Mp3,
            mp3BitrateKbps: 320,
            quality: 0.5,
            sampleRateHz: 44_100);

        // 44100 Hz at Quality 0.25 -> 11025 Hz -> MPEG-2.5 cap of 64 kbps.
        var quarterQuality = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Mp3,
            mp3BitrateKbps: 320,
            quality: 0.25,
            sampleRateHz: 44_100);

        Assert.Equal(10L * 160 * 1000 / 8, halfQuality);
        Assert.Equal(10L * 64 * 1000 / 8, quarterQuality);
    }
}
