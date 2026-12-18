using System.Diagnostics;
using FFMpegCore;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Perf)]
[RequiresFfmpeg]
public class AudioPipelinePerfTests(ITestOutputHelper output)
{
    [Fact]
    public async Task StreamingPipeline_5MinMp3Export_CompletesWithZeroTempWavs()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var inputMp3 = await GenerateToneMp3Async(dir.GetFilePath("tone-5m.mp3"), durationSeconds: 300, ct);
        var outputMp3 = dir.GetFilePath("exported-5m.mp3");

        var tempFilesBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

        var sw = Stopwatch.StartNew();
        var rendered = await AudioProcessor.ApplyEffectsAsync(
            inputMp3,
            outputMp3,
            new AudioEffectsSettings
            {
                Tempo = 1.0,
                Pitch = 1.0,
                BassGainDb = 3.0,
                Volume = 1.2,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 192
            },
            new AudioProcessingOptions(
                MaxInputDuration: TimeSpan.FromMinutes(30),
                MaxOutputDuration: TimeSpan.FromMinutes(60)),
            cancellationToken: ct);
        sw.Stop();

        Assert.True(File.Exists(outputMp3));
        Assert.InRange(rendered.Duration.TotalSeconds, 295, 305);
        FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);

        output.WriteLine(
            $"5-min MP3 streaming export completed in {sw.Elapsed.TotalSeconds:F2}s " +
            $"(output: {new FileInfo(outputMp3).Length / 1024.0 / 1024.0:F2} MB, 0 temp WAVs).");
    }

    [Fact]
    public async Task StreamingPipeline_60MinMp3OutputFrom30MinSourceAtHalfTempo_CompletesWithZeroTempWavs()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;

        // Reproduces the CORE-03 production failure: a 30-min MP3 slowed to 0.5x tempo (60-min output).
        // With legacy temp WAVs this required ~1.38 GB in /tmp and failed with ENOSPC on a 1 GB tmpfs.
        var inputMp3 = await GenerateToneMp3Async(dir.GetFilePath("tone-30m.mp3"), durationSeconds: 1800, ct);
        var outputMp3 = dir.GetFilePath("exported-60m.mp3");

        var tempFilesBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

        var sw = Stopwatch.StartNew();
        var rendered = await AudioProcessor.ApplyEffectsAsync(
            inputMp3,
            outputMp3,
            new AudioEffectsSettings
            {
                Tempo = 0.5,
                Pitch = 1.0,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 128
            },
            new AudioProcessingOptions(
                MaxInputDuration: TimeSpan.FromMinutes(30),
                MaxOutputDuration: TimeSpan.FromMinutes(60)),
            cancellationToken: ct);
        sw.Stop();

        Assert.True(File.Exists(outputMp3));
        Assert.InRange(rendered.Duration.TotalSeconds, 3580, 3620);
        FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);

        output.WriteLine(
            $"60-min MP3 streaming export (30-min @ 0.5x tempo) completed in {sw.Elapsed.TotalSeconds:F2}s " +
            $"(output: {new FileInfo(outputMp3).Length / 1024.0 / 1024.0:F2} MB, 0 temp WAVs).");
    }

    private static async Task<string> GenerateToneMp3Async(
        string outputPath,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        var created = await FFMpegArguments
            .FromFileInput(
                $"sine=frequency=440:sample_rate=44100:duration={durationSeconds}",
                verifyExists: false,
                options => options.WithCustomArgument("-f lavfi"))
            .OutputToFile(outputPath, overwrite: true, options => options
                .WithAudioCodec("libmp3lame")
                .WithCustomArgument("-ac 2 -b:a 128k"))
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        Assert.True(created.Success);
        return outputPath;
    }
}
