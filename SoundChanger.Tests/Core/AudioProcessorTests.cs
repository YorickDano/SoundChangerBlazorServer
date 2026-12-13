using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class AudioProcessorTests
{
    [Fact]
    public async Task ApplyEffectsAsync_WritesWavWithEffects()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteWave(dir.RootPath);
        var output = dir.GetFilePath("processed.wav");

        await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            TestAudioData.WavEffects(tempo: 1.1, pitch: 0.9, volume: 0.8),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 0);
        Assert.InRange(AudioMetadataProber.GetDuration(output).TotalSeconds, 0.5, 2.0);
    }

    [Fact]
    public void GetDuration_ReadsWaveMetadata()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteWave(dir.RootPath, seconds: 2.0);

        var duration = AudioMetadataProber.GetDuration(input);

        Assert.InRange(duration.TotalSeconds, 1.9, 2.1);
    }

    [Fact]
    public void GetAudioInfo_ReadsAiffAtCustomSampleRate()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteAiff(dir.RootPath, "custom48k.aiff", seconds: 1.0, sampleRate: 48_000);

        var info = AudioMetadataProber.GetAudioInfo(input);

        Assert.Equal(48_000, info.SampleRateHz);
        Assert.Equal(1, info.Channels);
        Assert.InRange(info.Duration.TotalSeconds, 0.95, 1.05);
    }

    [Fact]
    public async Task ApplyEffectsAsync_RejectsUnsupportedOutput()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteWave(dir.RootPath);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            AudioProcessor.ApplyEffectsAsync(
                input,
                dir.GetFilePath("output.ogg"),
                new AudioEffectsSettings(),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CutAsync_RejectsInvalidRange()
    {
        using var dir = new TestDirectory();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            AudioProcessor.CutAsync(
                dir.GetFilePath("missing.wav"),
                dir.GetFilePath("out.wav"),
                TestAudioData.WavCut(startSeconds: 5, endSeconds: 5),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CutAsync_KeepSelection_WritesSubSecondTrimmedWav()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteWave(dir.RootPath, "source.wav", seconds: 3.0);
        var output = dir.GetFilePath("trimmed.wav");

        await AudioProcessor.CutAsync(
            input,
            output,
            TestAudioData.WavCut(0.5, 1.75, AudioCutMode.KeepSelection, fadeInSeconds: 0.1, fadeOutSeconds: 0.1),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.InRange(AudioMetadataProber.GetDuration(output).TotalSeconds, 1.2, 1.3);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_WithCrossfade_WritesStitchedWav()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteWave(dir.RootPath, "source.wav", seconds: 3.0);
        var output = dir.GetFilePath("stitched.wav");

        await AudioProcessor.CutAsync(
            input,
            output,
            TestAudioData.WavCut(1.0, 2.0, AudioCutMode.RemoveSelection, crossfadeSeconds: 0.25),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.InRange(AudioMetadataProber.GetDuration(output).TotalSeconds, 1.7, 1.8);
    }

    [Fact]
    public async Task CutAsync_RejectsUnsupportedOutput()
    {
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WriteWave(dir.RootPath, seconds: 2.0);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            AudioProcessor.CutAsync(
                input,
                dir.GetFilePath("out.ogg"),
                new AudioCutSettings { StartSeconds = 0.2, EndSeconds = 1.0 },
                cancellationToken: TestContext.Current.CancellationToken));
    }
}
