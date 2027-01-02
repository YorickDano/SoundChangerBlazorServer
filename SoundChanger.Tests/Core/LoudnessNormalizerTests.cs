using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public sealed class LoudnessNormalizerTests
{
    [Fact]
    public void TryParseMeasurement_ExtractsTrailingFfmpegJsonBlock()
    {
        const string stderr = """
            Input #0, f32le, from 'pipe:0':
              Duration: N/A, bitrate: 2822 kb/s
            [Parsed_loudnorm_0 @ 0x1234]
            {
                "input_i" : "-28.42",
                "input_tp" : "-12.15",
                "input_lra" : "3.20",
                "input_thresh" : "-38.50",
                "output_i" : "-14.01",
                "output_tp" : "-1.50",
                "output_lra" : "3.10",
                "output_thresh" : "-24.10",
                "normalization_type" : "dynamic",
                "target_offset" : "0.12"
            }
            """;

        var parsed = LoudnessNormalizer.TryParseMeasurement(stderr);

        Assert.NotNull(parsed);
        Assert.Equal(-28.42, parsed.Value.InputI, 2);
        Assert.Equal(-12.15, parsed.Value.InputTp, 2);
        Assert.Equal(3.20, parsed.Value.InputLra, 2);
        Assert.Equal(-38.50, parsed.Value.InputThresh, 2);
        Assert.Equal(0.12, parsed.Value.TargetOffset, 2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json here")]
    [InlineData("""{"input_i":"-inf","input_tp":"-inf","input_lra":"0.00","input_thresh":"-inf","target_offset":"inf"}""")]
    [InlineData("""{"input_i":"-85.0","input_tp":"-70.0","input_lra":"0.00","input_thresh":"-95.0","target_offset":"0.00"}""")]
    [InlineData("""{"input_i":"-20.0"}""")]
    public void TryParseMeasurement_ReturnsNullForSilenceOrInvalidPayload(string stderr)
    {
        Assert.Null(LoudnessNormalizer.TryParseMeasurement(stderr));
    }

    [Fact]
    public void BuildPass2Filter_FormatsLinearLoudnormAndOptionalPostGain()
    {
        var m = new LoudnessNormalizer.LoudnessMeasurement(-24.5, -6.2, 4.1, -34.8, 0.35);

        var neutral = m.BuildPass2Filter(1.0);
        Assert.Equal(
            "loudnorm=I=-14:TP=-1.5:LRA=11:measured_I=-24.5:measured_LRA=4.1:measured_TP=-6.2:measured_thresh=-34.8:offset=0.35:linear=true:print_format=none",
            neutral);

        var cut = m.BuildPass2Filter(0.5);
        Assert.EndsWith(",volume=0.5", cut);
        Assert.DoesNotContain("alimiter", cut);

        var boost = m.BuildPass2Filter(1.5);
        Assert.EndsWith(",volume=1.5,alimiter=limit=0.99:attack=5:release=50:level=false", boost);
    }

    [Fact]
    public void SettingsSummaryAndFileName_ReflectNormalizeLoudness()
    {
        var settings = new AudioEffectsSettings
        {
            NormalizeLoudness = true,
            OutputFormat = AudioOutputFormat.Mp3,
            Mp3BitrateKbps = 192
        };

        Assert.Contains("_LUFS-14_", AudioFileName.ForEffects("Song", settings));
        Assert.Contains("-14 LUFS", AudioJobSummaryFormatter.ForEffects(settings));
        Assert.False(settings.WithResetEffects().NormalizeLoudness);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_NormalizeLoudness_RaisesQuietTrackAndPreservesSampleRate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var quietInput = WriteSineWave(dir.RootPath, "quiet.wav", seconds: 3.0, amplitude: 0.03f, sampleRate: 44100);
        var normalizedWav = Path.Combine(dir.RootPath, "norm.wav");
        var normalizedMp3 = Path.Combine(dir.RootPath, "norm.mp3");

        var stages = new List<string>();
        var progress = new SyncProgress(p =>
        {
            if (!string.IsNullOrEmpty(p.Stage))
            {
                stages.Add(p.Stage);
            }
        });

        var wavInfo = await AudioProcessor.ApplyEffectsAsync(
            quietInput,
            normalizedWav,
            new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav },
            new AudioProcessingOptions(Progress: progress),
            ct);

        Assert.Equal(44100, wavInfo.SampleRateHz);
        Assert.Contains(AudioJobStages.MeasuringLoudness, stages);
        Assert.Contains(AudioJobStages.RenderingWav, stages);

        using (var reader = new WaveFileReader(normalizedWav))
        {
            Assert.Equal(44100, reader.WaveFormat.SampleRate);
            var rms = MeasureRms(reader.ToSampleProvider());
            // Original amplitude 0.03f has RMS ~0.021 (-33.5 dBFS); -14 LUFS sine lands near ~0.20 RMS.
            Assert.InRange(rms, 0.14, 0.35);
        }

        var mp3Info = await AudioProcessor.ApplyEffectsAsync(
            quietInput,
            normalizedMp3,
            new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Mp3 },
            cancellationToken: ct);

        Assert.Equal(44100, mp3Info.SampleRateHz);
        Assert.True(new FileInfo(normalizedMp3).Length > 1000);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_NormalizeLoudness_AppliesManualVolumeAfterNormalization()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var input = WriteSineWave(dir.RootPath, "source.wav", seconds: 3.0, amplitude: 0.05f, sampleRate: 44100);
        var fullPath = Path.Combine(dir.RootPath, "norm-1x.wav");
        var halfPath = Path.Combine(dir.RootPath, "norm-05x.wav");

        await AudioProcessor.ApplyEffectsAsync(
            input,
            fullPath,
            new AudioEffectsSettings { NormalizeLoudness = true, Volume = 1.0, OutputFormat = AudioOutputFormat.Wav },
            cancellationToken: ct);
        await AudioProcessor.ApplyEffectsAsync(
            input,
            halfPath,
            new AudioEffectsSettings { NormalizeLoudness = true, Volume = 0.5, OutputFormat = AudioOutputFormat.Wav },
            cancellationToken: ct);

        using var fullReader = new WaveFileReader(fullPath);
        using var halfReader = new WaveFileReader(halfPath);
        var fullRms = MeasureRms(fullReader.ToSampleProvider());
        var halfRms = MeasureRms(halfReader.ToSampleProvider());

        Assert.InRange(halfRms / fullRms, 0.45, 0.55);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_NormalizeLoudness_HandlesDigitalSilenceGracefully()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var silent = WriteSineWave(dir.RootPath, "silent.wav", seconds: 2.0, amplitude: 0f, sampleRate: 44100);
        var output = Path.Combine(dir.RootPath, "silent-out.wav");

        var info = await AudioProcessor.ApplyEffectsAsync(
            silent,
            output,
            new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav },
            cancellationToken: ct);

        Assert.Equal(44100, info.SampleRateHz);
        Assert.True(new FileInfo(output).Length > 44);
    }

    private static string WriteSineWave(
        string directory,
        string name,
        double seconds,
        float amplitude,
        int sampleRate)
    {
        var path = Path.Combine(directory, name);
        var samples = Signals.Sine(sampleRate, channels: 2, seconds, amplitude: amplitude);
        using var writer = new WaveFileWriter(path, new WaveFormat(sampleRate, 16, 2));
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private static double MeasureRms(ISampleProvider provider)
    {
        var buffer = new float[4096];
        double sumSquares = 0;
        long count = 0;
        int read;
        while ((read = provider.Read(buffer.AsSpan())) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                sumSquares += (double)buffer[i] * buffer[i];
            }

            count += read;
        }

        return count > 0 ? Math.Sqrt(sumSquares / count) : 0;
    }

    private sealed class SyncProgress(Action<AudioJobProgress> onReport) : IProgress<AudioJobProgress>
    {
        public void Report(AudioJobProgress value) => onReport(value);
    }
}
