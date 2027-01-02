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
    public void BuildPass2Filter_FormatsLinearLoudnormClampsHotInputsAndPostGain()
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

        // Overdrive above MaxNormalizedVolume (2x) clamps to 2x.
        var clampedBoost = m.BuildPass2Filter(8.0);
        Assert.Contains(",volume=2,", clampedBoost);

        // Hot input > 0 LUFS clamps measured_I and measured_thresh to 0 so FFmpeg accepts it.
        var hot = new LoudnessNormalizer.LoudnessMeasurement(3.2, 0.5, 0.1, 1.4, -0.2);
        var hotFilter = hot.BuildPass2Filter(1.0);
        Assert.Contains("measured_I=0:", hotFilter);
        Assert.Contains("measured_thresh=0:", hotFilter);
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
    public async Task ApplyEffectsAsync_NormalizeLoudness_RaisesQuietTrackPreservesRateAndScalesTwoPassProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var quietInput = AudioTestFiles.WritePcmWave(dir.RootPath, "quiet.wav", seconds: 3.0, sampleRate: 44100, channels: 2, amplitude: 0.03f);
        var normalizedWav = Path.Combine(dir.RootPath, "norm.wav");
        var normalizedMp3 = Path.Combine(dir.RootPath, "norm.mp3");

        var reports = new List<AudioJobProgress>();
        var syncProgress = new ActionProgress(p => { lock (reports) reports.Add(p); });

        var wavInfo = await AudioProcessor.ApplyEffectsAsync(
            quietInput,
            normalizedWav,
            new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav },
            new AudioProcessingOptions(Progress: syncProgress),
            ct);

        Assert.Equal(44100, wavInfo.SampleRateHz);
        var pass1Reports = reports.Where(r => r.Stage == AudioJobStages.MeasuringLoudness && r.Percent.HasValue).ToList();
        var pass2Reports = reports.Where(r => r.Stage == AudioJobStages.RenderingWav && r.Percent.HasValue).ToList();
        Assert.NotEmpty(pass1Reports);
        Assert.NotEmpty(pass2Reports);
        Assert.All(pass1Reports, r => Assert.InRange(r.Percent!.Value, 0.0, 45.01));
        Assert.All(pass2Reports, r => Assert.InRange(r.Percent!.Value, 45.0, 99.01));
        Assert.True(pass2Reports[^1].Percent > 50.0);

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
    public async Task ApplyEffectsAsync_NormalizeLoudness_HandlesHotClippedAudioAboveZeroLufs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        // Full-scale 0 dBFS square wave measures > 0 LUFS under EBU R128 K-weighting.
        var hotInput = Path.Combine(dir.RootPath, "hot-square.wav");
        const int sampleRate = 44100;
        var samples = new float[sampleRate * 2 * 3];
        for (var i = 0; i < samples.Length; i += 2)
        {
            var frame = i / 2;
            var v = ((frame / 20) % 2 == 0) ? 0.999f : -0.999f;
            samples[i] = v;
            samples[i + 1] = v;
        }
        using (var writer = new WaveFileWriter(hotInput, new WaveFormat(sampleRate, 16, 2)))
        {
            writer.WriteSamples(samples, 0, samples.Length);
        }

        var output = Path.Combine(dir.RootPath, "hot-norm.wav");
        var info = await AudioProcessor.ApplyEffectsAsync(
            hotInput,
            output,
            new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav },
            cancellationToken: ct);

        Assert.Equal(44100, info.SampleRateHz);
        using var reader = new WaveFileReader(output);
        var rms = MeasureRms(reader.ToSampleProvider());
        Assert.InRange(rms, 0.08, 0.35);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_NormalizeLoudness_AppliesManualVolumeAfterNormalization()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "source.wav", seconds: 3.0, sampleRate: 44100, channels: 2, amplitude: 0.05f);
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
    public async Task RenderVersionAsync_MultiEditReplay_PreservesEarlierNormalizationAcrossSubsequentEdits()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var quietInput = AudioTestFiles.WritePcmWave(dir.RootPath, "quiet.wav", seconds: 3.0, sampleRate: 44100, channels: 2, amplitude: 0.03f);

        // Edit 1 normalizes quiet track to -14 LUFS, Edit 2 adjusts tempo with NormalizeLoudness = false.
        var tempoOut = Path.Combine(dir.RootPath, "norm-then-tempo.wav");
        await AudioProcessor.RenderVersionAsync(
            quietInput,
            tempoOut,
            [
                new AudioEdit.Effects(new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav }),
                new AudioEdit.Effects(new AudioEffectsSettings { Tempo = 1.1, NormalizeLoudness = false, OutputFormat = AudioOutputFormat.Wav })
            ],
            AudioRanges.DefaultMp3BitrateKbps,
            default,
            ct);

        using (var reader = new WaveFileReader(tempoOut))
        {
            var rms = MeasureRms(reader.ToSampleProvider());
            Assert.InRange(rms, 0.14, 0.35);
        }

        // Edit 1 normalizes, Edit 2 trims with fade-out -> fade-out reaches silence cleanly.
        var cutOut = Path.Combine(dir.RootPath, "norm-then-cut.wav");
        await AudioProcessor.RenderVersionAsync(
            quietInput,
            cutOut,
            [
                new AudioEdit.Effects(new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav }),
                new AudioEdit.Cut(new AudioCutSettings
                {
                    StartSeconds = 0.0,
                    EndSeconds = 2.0,
                    FadeOutSeconds = 0.5,
                    OutputFormat = AudioOutputFormat.Wav
                }, TimeSpan.FromSeconds(3.0))
            ],
            AudioRanges.DefaultMp3BitrateKbps,
            default,
            ct);

        using (var reader = new WaveFileReader(cutOut))
        {
            var all = ReadAllSamples(reader.ToSampleProvider());
            var midRms = ComputeRms(all.AsSpan(all.Length / 4, all.Length / 4));
            var tailRms = ComputeRms(all.AsSpan(all.Length - 2000));
            Assert.InRange(midRms, 0.14, 0.35);
            Assert.True(tailRms < 0.02, $"Expected fade-out tail near silence, got RMS {tailRms:0.####}.");
        }
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_NormalizeLoudness_HandlesDigitalSilenceGracefully()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var silent = AudioTestFiles.WritePcmWave(dir.RootPath, "silent.wav", seconds: 2.0, sampleRate: 44100, channels: 2, amplitude: 0f);
        var output = Path.Combine(dir.RootPath, "silent-out.wav");

        var info = await AudioProcessor.ApplyEffectsAsync(
            silent,
            output,
            new AudioEffectsSettings { NormalizeLoudness = true, OutputFormat = AudioOutputFormat.Wav },
            cancellationToken: ct);

        Assert.Equal(44100, info.SampleRateHz);
        Assert.True(new FileInfo(output).Length > 44);
    }

    private static float[] ReadAllSamples(ISampleProvider provider)
    {
        var list = new List<float>();
        var buffer = new float[4096];
        int read;
        while ((read = provider.Read(buffer.AsSpan())) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                list.Add(buffer[i]);
            }
        }

        return [.. list];
    }

    private static double MeasureRms(ISampleProvider provider) =>
        ComputeRms(ReadAllSamples(provider));

    private static double ComputeRms(ReadOnlySpan<float> samples)
    {
        double sumSquares = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            sumSquares += (double)samples[i] * samples[i];
        }

        return samples.Length > 0 ? Math.Sqrt(sumSquares / samples.Length) : 0;
    }

    private sealed class ActionProgress(Action<AudioJobProgress> onReport) : IProgress<AudioJobProgress>
    {
        public void Report(AudioJobProgress value) => onReport(value);
    }
}
