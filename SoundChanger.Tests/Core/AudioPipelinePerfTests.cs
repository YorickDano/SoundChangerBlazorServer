using System.Diagnostics;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class AudioPipelinePerfTests(ITestOutputHelper output)
{
    [FfmpegFact(Explicit = true)]
    public async Task StreamingPipeline_5MinMp3Export_Completes()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var inputMp3 = await FfmpegTestHelpers.CreateToneMp3Async(dir.GetFilePath("tone-5m.mp3"), durationSeconds: 300, ct);
        var outputMp3 = dir.GetFilePath("exported-5m.mp3");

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

        output.WriteLine(
            $"5-min MP3 streaming export completed in {sw.Elapsed.TotalSeconds:F2}s " +
            $"(output: {new FileInfo(outputMp3).Length / 1024.0 / 1024.0:F2} MB).");
    }
}
