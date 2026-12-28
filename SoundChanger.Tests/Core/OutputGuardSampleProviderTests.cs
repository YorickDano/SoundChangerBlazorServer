using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class OutputGuardSampleProviderTests
{
    [Fact]
    public void Read_ExceedingMaxFrames_ThrowsOutputTooLong()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(1000, channels: 2);
        // MaxDuration = 1.0 s (+0.5 s margin = 1500 frames); supply 2000 frames.
        var source = new ArraySampleProvider(new float[2000 * 2], format);
        var guard = new OutputGuardSampleProvider(source, maxDuration: TimeSpan.FromSeconds(1.0));
        var buffer = new float[500 * 2];

        var ex = Assert.Throws<UserFacingException>(() =>
        {
            while (guard.Read(buffer) > 0)
            {
            }
        });

        Assert.Contains("outputs up to", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_ExceedingWavBytes_ThrowsWavTooLarge()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(1000, channels: 2);
        // 44-byte header + 100 frames * 2 channels * 2 bytes = 444 bytes.
        var source = new ArraySampleProvider(new float[200 * 2], format);
        var guard = new OutputGuardSampleProvider(
            source,
            maxDuration: TimeSpan.FromMinutes(1),
            maxWavBytes: 444);
        var buffer = new float[60 * 2];

        var ex = Assert.Throws<UserFacingException>(() =>
        {
            while (guard.Read(buffer) > 0)
            {
            }
        });

        Assert.Contains("WAV format limit", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_CancelledToken_ThrowsOperationCanceledException()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(1000, channels: 1);
        var source = new ArraySampleProvider(new float[100], format);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var guard = new OutputGuardSampleProvider(
            source,
            maxDuration: TimeSpan.FromMinutes(1),
            cancellationToken: cts.Token);

        Assert.Throws<OperationCanceledException>(() => guard.Read(new float[16]));
    }

    [Fact]
    public void Read_TracksMediaInfoAndReportsProgress()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(1000, channels: 2);
        var source = new ArraySampleProvider(new float[1000 * 2], format);
        var reported = new List<TimeSpan>();
        var guard = new OutputGuardSampleProvider(
            source,
            maxDuration: TimeSpan.FromMinutes(1),
            onProgress: reported.Add);

        var buffer = new float[250 * 2];
        while (guard.Read(buffer) > 0)
        {
        }

        Assert.Equal(1000, guard.TotalFrames);
        Assert.Equal(TimeSpan.FromSeconds(1.0), guard.Duration);
        Assert.Equal(TimeSpan.FromSeconds(1.0), guard.MediaInfo.Duration);
        Assert.Equal(1000, guard.MediaInfo.SampleRateHz);
        Assert.Equal(2, guard.MediaInfo.Channels);
        Assert.Equal(4, reported.Count);
    }
}
