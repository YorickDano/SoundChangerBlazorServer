using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Tests.Core;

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

    [Theory]
    [InlineData(1, 66_150)]
    [InlineData(2, 132_300)]
    public void M4a_EstimateCapsPayloadAtAacFrameLimitBeforeContainerOverhead(int channels, int limitBps)
    {
        Assert.True(AudioRanges.RequiresChannelCount(AudioOutputFormat.M4a));
        Assert.Equal(limitBps, AudioRanges.AacPayloadLimitBps(11_025, channels));
        var estimate = AudioSizeEstimator.EstimateBytes(TimeSpan.FromSeconds(10), AudioOutputFormat.M4a,
            256, quality: 0.25, sampleRateHz: 44_100, channels: channels);
        var payload = 10L * limitBps / 8;
        Assert.InRange(estimate, payload, payload + 8192);
    }

    [Theory]
    [InlineData(44_100, 2, 1, 44_100)]
    [InlineData(48_000, 1, 1, 48_000)]
    [InlineData(44_100, 1, 0.25, 11_025)]
    public void M4aReservation_CoversFullAacFramesAndMetadata(
        int sourceRate, int channels, double quality, int outputRate)
    {
        var duration = TimeSpan.FromSeconds(60);
        var cover = new CoverArt(new byte[30_000]);
        var frames = (long)Math.Ceiling(60d * outputRate / 1024);
        var maximumPayload = frames * 768 * channels;
        var reserved = AudioSizeEstimator.ReservationBytes(
            duration, AudioOutputFormat.M4a, 128, quality, sourceRate, channels, cover);
        Assert.InRange(reserved, maximumPayload + frames * 4 + cover.Jpeg.Length,
            maximumPayload + frames * 4 + cover.Jpeg.Length + 12_288);
        Assert.Equal(reserved, AudioSizeEstimator.ReservationBytes(
            duration, AudioOutputFormat.M4a, 256, quality, sourceRate, channels, cover));
        Assert.True(reserved >= AudioSizeEstimator.EstimateBytes(
            duration, AudioOutputFormat.M4a, 128, quality, sourceRate, channels, cover));
    }

    [Fact]
    public void EstimateBytes_FlacOpusM4a_UsesConservativeBoundsAndOpusMonoCap()
    {
        var duration = TimeSpan.FromSeconds(10);

        var flac = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Flac,
            sampleRateHz: 44_100,
            channels: 2);
        var opusStereo = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Opus,
            mp3BitrateKbps: 320,
            sampleRateHz: 44_100,
            channels: 2);
        var opusMono = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Opus,
            mp3BitrateKbps: 320,
            sampleRateHz: 44_100,
            channels: 1);
        var m4a = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.M4a,
            mp3BitrateKbps: 256,
            sampleRateHz: 44_100,
            channels: 2);

        Assert.Equal(10L * 44_100 * 2 * 2 + 8192, flac);
        Assert.Equal(10L * 320 * 1000 / 8, opusStereo);
        Assert.Equal(10L * 256 * 1000 / 8, opusMono);
        Assert.InRange(m4a, 320_000, 330_000);

        // Only WAV is bound by the 4 GiB RIFF ceiling.
        var oversizedBytes = AudioSizeEstimator.MaxSafeWavBytes + 1;
        AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.Flac);
        AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.Opus);
        AudioSizeEstimator.EnsureOutputSizeAllowed(oversizedBytes, AudioOutputFormat.M4a);
    }

    [Fact]
    public void EstimateBytes_AccountsForCoverArtOnAllFormatsExceptWav()
    {
        var duration = TimeSpan.FromSeconds(5);
        var cover = new CoverArt(new byte[30_000]);

        var mp3Without = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Mp3);
        var mp3With = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Mp3, cover: cover);
        var m4aWithout = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.M4a);
        var m4aWith = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.M4a, cover: cover);
        var flacWithout = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Flac);
        var flacWith = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Flac, cover: cover);
        var opusWithout = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Opus);
        var opusWith = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Opus, cover: cover);
        var wavWithout = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Wav);
        var wavWith = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Wav, cover: cover);

        Assert.Equal(30_000 + 4096, mp3With - mp3Without);
        Assert.Equal(30_000 + 4096, m4aWith - m4aWithout);
        Assert.Equal(30_000 + 4096, flacWith - flacWithout);
        Assert.Equal(40_000 + 4096, opusWith - opusWithout); // 4/3 base64 expansion
        Assert.Equal(0, wavWith - wavWithout);
    }
}
