using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class AudioProcessorTests
{
    [Fact]
    public async Task ProcessAsync_WritesWavWithEffects()
    {
        using var temp = new TempDirectory();
        var input = AudioTestData.CreateWave(temp.Path);
        var output = temp.File("processed.wav");
        var settings = new AudioFileChangeSettings
        {
            Tempo = 1.1,
            Pitch = 0.9,
            Volume = 0.8,
            Quality = 1.0,
            OutputFormat = AudioOutputFormat.Wav
        };

        await AudioProcessor.ProcessAsync(
            input,
            output,
            settings,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 0);
        Assert.InRange(AudioProcessor.GetDuration(output).TotalSeconds, 0.5, 2.0);
    }

    [Fact]
    public void GetDuration_ReadsWaveMetadata()
    {
        using var temp = new TempDirectory();
        var input = AudioTestData.CreateWave(temp.Path, seconds: 2.0);

        var duration = AudioProcessor.GetDuration(input);

        Assert.InRange(duration.TotalSeconds, 1.9, 2.1);
    }

    [Fact]
    public async Task ProcessAsync_RejectsUnsupportedOutput()
    {
        using var temp = new TempDirectory();
        var input = AudioTestData.CreateWave(temp.Path);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            AudioProcessor.ProcessAsync(
                input,
                temp.File("output.ogg"),
                new AudioFileChangeSettings(),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CutAsync_RejectsInvalidRange()
    {
        using var temp = new TempDirectory();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            AudioProcessor.CutAsync(
                temp.File("missing.wav"),
                temp.File("out.wav"),
                startSeconds: 5,
                endSeconds: 5,
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CutAsync_KeepSelection_WritesSubSecondTrimmedWav()
    {
        using var temp = new TempDirectory();
        var input = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 3.0);
        var output = temp.File("trimmed.wav");

        await AudioProcessor.CutAsync(
            input,
            output,
            new AudioCutSettings
            {
                StartSeconds = 0.5,
                EndSeconds = 1.75,
                FadeInSeconds = 0.1,
                FadeOutSeconds = 0.1,
                Mode = AudioCutMode.KeepSelection,
                OutputFormat = AudioOutputFormat.Wav
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.InRange(AudioProcessor.GetDuration(output).TotalSeconds, 1.2, 1.3);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_WithCrossfade_WritesStitchedWav()
    {
        using var temp = new TempDirectory();
        var input = AudioTestData.CreateWave(temp.Path, "source.wav", seconds: 3.0);
        var output = temp.File("stitched.wav");

        await AudioProcessor.CutAsync(
            input,
            output,
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                CrossfadeSeconds = 0.25,
                Mode = AudioCutMode.RemoveSelection,
                OutputFormat = AudioOutputFormat.Wav
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.InRange(AudioProcessor.GetDuration(output).TotalSeconds, 1.7, 1.8);
    }

    [Fact]
    public async Task CutAsync_RejectsUnsupportedOutput()
    {
        using var temp = new TempDirectory();
        var input = AudioTestData.CreateWave(temp.Path, seconds: 2.0);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            AudioProcessor.CutAsync(
                input,
                temp.File("out.ogg"),
                new AudioCutSettings { StartSeconds = 0.2, EndSeconds = 1.0 },
                cancellationToken: TestContext.Current.CancellationToken));
    }
}
