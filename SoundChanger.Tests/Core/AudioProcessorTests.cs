using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class AudioProcessorTests
{
    [FfmpegTheory]
    [InlineData("flac", "flac", true, null)]
    [InlineData("m4a", "aac", false, null)]
    [InlineData("opus", "libopus", false, null)]
    [InlineData("ogg", "libvorbis", false, null)]
    [InlineData("ogg", "flac", false, null)]
    [InlineData("webm", "libopus", false, null)]
    [InlineData("webm", "libopus", false, "Channel artist")]
    public async Task ConvertToMp3Async_KeepsSourceTags(string extension, string codec, bool includeCover, string? author)
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        var cover = includeCover ? dir.WriteBytes("front.png", FfmpegTestHelpers.CreateZeroPng(32, 32)) : null;
        var path = await FfmpegTestHelpers.CreateAudioFixtureAsync(
            dir.RootPath, "original." + extension, codec, cover, forceFormat: null, ct, includeTags: true);

        AudioFile source;
        if (author is null)
        {
            await using var stream = File.OpenRead(path);
            source = await ws.AudioService.ImportUploadAsync("Studio." + extension, stream.Length, stream, ct);
        }
        else
        {
            var downloaded = Path.Combine(ws.RootPath, "download." + extension);
            File.Copy(path, downloaded);
            source = ws.AudioService.AddTrack(AudioFile.FromFilePath(downloaded) with
            {
                Title = "Studio", Author = author, VideoId = "test-video"
            });
        }

        var output = await ws.AudioService.ConvertToMp3Async(source.Id, ct);
        using var doc = System.Text.Json.JsonDocument.Parse(await RunFfprobeJsonAsync(output.FullPath, ct));
        var tags = doc.RootElement.GetProperty("format").GetProperty("tags").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Studio", tags["title"]);
        Assert.Equal(author ?? "Artist", tags["artist"]);
        Assert.Equal("Album", tags["album"]);
        Assert.Equal("7", tags["track"]);
        Assert.Equal("2025", tags["date"]);
        Assert.DoesNotContain("handler_name", tags.Keys, StringComparer.OrdinalIgnoreCase);
        if (includeCover)
        {
            await FfmpegTestHelpers.AssertHasAttachedPictureStreamAsync(output.FullPath, ct);
        }
    }

    [Fact]
    public async Task ConvertToMp3Async_MissingInput_ExceptionTextHasNoPath()
    {
        using var dir = new TestDirectory();
        var error = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            AudioProcessor.ConvertToMp3Async(dir.GetFilePath("private.wav"), dir.GetFilePath("out.mp3"),
                cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(error.FileName);
        Assert.DoesNotContain(dir.RootPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private.wav", error.ToString(), StringComparison.Ordinal);
    }

    [FfmpegFact]
    public async Task ConvertToMp3Async_InvalidInput_ScrubsFfmpegErrorAndCleansOutput()
    {
        using var dir = new TestDirectory();
        var source = dir.WriteText("private-recording.wav", "not audio");
        var output = dir.GetFilePath("private-result.mp3");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AudioProcessor.ConvertToMp3Async(source, output, cancellationToken: TestContext.Current.CancellationToken));
        Assert.DoesNotContain(dir.RootPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-recording.wav", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-result.mp3", error.ToString(), StringComparison.Ordinal);
        Assert.Matches(@"^FFmpeg failed \(exit -?\d+, stderr: len=\d+,sha256=[0-9a-f]{8}\)$", error.Message);
        Assert.Null(error.InnerException);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void BuildEffectsPipeline_NeutralSettings_ReturnsSourceUnchanged()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var source = new ArraySampleProvider(new float[256], format);

        var defaultPipeline = AudioProcessor.BuildEffectsPipeline(source, AudioEffectsSettings.Default);
        Assert.Same(source, defaultPipeline);

        var withinEpsilon = new AudioEffectsSettings
        {
            Tempo = 1.0,
            Pitch = 1.0,
            Volume = 1.00004,
            BassGainDb = 0.04,
            Quality = 1.0
        };

        var epsilonPipeline = AudioProcessor.BuildEffectsPipeline(source, withinEpsilon);
        Assert.Same(source, epsilonPipeline);
    }

    [Theory]
    [InlineData(1.1, 1.0, 1.0, 0.0, 1.0)]
    [InlineData(1.0, 0.9, 1.0, 0.0, 1.0)]
    [InlineData(1.0, 1.0, 1.0, -3.0, 1.0)]
    [InlineData(1.0, 1.0, 1.0, 0.0, 0.5)]
    public void BuildEffectsPipeline_AnyActivePreVolumeStage_AppendsLimiter(
        double tempo,
        double pitch,
        double volume,
        double bassGainDb,
        double quality)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var source = new ArraySampleProvider(new float[256], format);
        var settings = new AudioEffectsSettings
        {
            Tempo = tempo,
            Pitch = pitch,
            Volume = volume,
            BassGainDb = bassGainDb,
            Quality = quality
        };

        var pipeline = AudioProcessor.BuildEffectsPipeline(source, settings);

        Assert.IsType<LimiterSampleProvider>(pipeline);
    }

    [Fact]
    public void BuildEffectsPipeline_PositiveVolumeBoost_RunsAfterLimiterAndClipsAtUnity()
    {
        const int sampleRate = 48_000;
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        var input = new float[sampleRate / 4];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = 0.9f * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
        }

        // +20 dB (10x) boost should push the wave hard into +/-1.0 (near square wave RMS > 0.9),
        // rather than being squashed back down to original loudness by the limiter.
        var settings = new AudioEffectsSettings
        {
            BassGainDb = 2.0,
            Volume = AudioRanges.VolumeDbToLinear(20.0)
        };
        var output = AudioProcessor.BuildEffectsPipeline(new ArraySampleProvider(input, format), settings)
            .ReadAll(1024);

        Assert.Equal(input.Length, output.Length);
        Assert.All(output, s => Assert.InRange(s, -1.0f, 1.0f));

        double sumSq = 0;
        for (var i = 1000; i < output.Length; i++)
        {
            sumSq += (double)output[i] * output[i];
        }
        var rms = Math.Sqrt(sumSq / (output.Length - 1000));
        Assert.True(rms > 0.9, $"Expected post-limiter +20 dB boost to reach near-full RMS, got {rms:F3}.");
    }

    [Fact]
    public async Task ApplyEffectsAsync_NeutralWav16_IsBitExact()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = dir.GetFilePath("neutral-in.wav");
        var output = dir.GetFilePath("neutral-out.wav");

        // Build a 16-bit PCM WAV with +/-0.99 noise and silence regions.
        const int sampleRate = 44_100;
        const int channels = 2;
        const int totalFrames = sampleRate;
        var pcmBytes = new byte[totalFrames * channels * 2];
        var rng = new Random(12345);
        for (var i = 0; i < totalFrames * channels; i++)
        {
            short sample = i < (totalFrames * channels) / 4
                ? (short)0
                : (short)Math.Round((rng.NextDouble() * 2.0 - 1.0) * 0.99 * short.MaxValue);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcmBytes.AsSpan(i * 2), sample);
        }

        using (var writer = new WaveFileWriter(input, new WaveFormat(sampleRate, 16, channels)))
        {
            writer.Write(pcmBytes, 0, pcmBytes.Length);
        }

        await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            TestAudioData.WavEffects(),
            cancellationToken: ct);

        using var outReader = new WaveFileReader(output);
        var outBytes = new byte[outReader.Length];
        var read = outReader.Read(outBytes, 0, outBytes.Length);
        Assert.Equal(pcmBytes.Length, read);
        Assert.Equal(pcmBytes, outBytes);
    }

    [Fact]
    public async Task ApplyEffectsAsync_WritesWavWithEffectsAndReturnsMetadata()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath);
        var output = dir.GetFilePath("processed.wav");

        var rendered = await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            TestAudioData.WavEffects(tempo: 1.1, pitch: 0.9, volume: 0.8),
            cancellationToken: ct);

        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 0);
        Assert.InRange(rendered.Duration.TotalSeconds, 0.5, 2.0);
        Assert.Equal(44100, rendered.SampleRateHz);
        Assert.Equal(1, rendered.Channels);

        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.InRange(probed.Duration.TotalSeconds, 0.5, 2.0);
        Assert.InRange(Math.Abs(rendered.Duration.TotalSeconds - probed.Duration.TotalSeconds), 0, 0.02);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_SixChannelPcmWav_DownmixesToStereo()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "surround51.wav", seconds: 0.5, sampleRate: 48_000, channels: 6);
        var output = dir.GetFilePath("processed.wav");

        var rendered = await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            TestAudioData.WavEffects(tempo: 1.1),
            cancellationToken: ct);

        Assert.True(File.Exists(output));
        Assert.Equal(2, rendered.Channels);
        Assert.Equal(48_000, rendered.SampleRateHz);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_Stereo96kWav_RendersAt48k()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "hires96k.wav", seconds: 0.5, sampleRate: 96_000, channels: 2);
        var output = dir.GetFilePath("processed.wav");

        var rendered = await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            TestAudioData.WavEffects(tempo: 1.1),
            cancellationToken: ct);

        Assert.True(File.Exists(output));
        Assert.Equal(2, rendered.Channels);
        Assert.Equal(48_000, rendered.SampleRateHz);
    }

    [FfmpegFact]
    public async Task ConvertToMp3Async_Source37800Hz_SnapsTo32000()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, "s.wav", seconds: 1.0, sampleRate: 37_800);
        var output = dir.GetFilePath("out.mp3");

        var converted = await AudioProcessor.ConvertToMp3Async(
            input,
            output,
            bitrateKbps: 128,
            options: new AudioProcessingOptions(
                KnownSourceInfo: new AudioMediaInfo(TimeSpan.FromSeconds(1.0), 37_800, 1)),
            cancellationToken: ct);

        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.Equal(32_000, probed.SampleRateHz);
        Assert.NotNull(converted);
        Assert.Equal(32_000, converted.Value.SampleRateHz);
        Assert.Equal(1, converted.Value.Channels);

        var withoutKnownInfo = await AudioProcessor.ConvertToMp3Async(
            input,
            dir.GetFilePath("out-unknown.mp3"),
            bitrateKbps: 128,
            cancellationToken: ct);
        Assert.Null(withoutKnownInfo);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_Mp3Output_Source37800Hz_MetadataMatchesFile()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, "s37800.wav", seconds: 1.0, sampleRate: 37_800);
        var output = dir.GetFilePath("out.mp3");

        var rendered = await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings
            {
                Tempo = 1.0,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 128
            },
            cancellationToken: ct);

        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.Equal(32_000, rendered.SampleRateHz);
        Assert.Equal(rendered.SampleRateHz, probed.SampleRateHz);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_Mp3ToMp3_StreamsEndToEnd()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var inputMp3 = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "input.mp3", seconds: 2.0, ct);
        var outputMp3 = dir.GetFilePath("output.mp3");

        var rendered = await AudioProcessor.ApplyEffectsAsync(
            inputMp3,
            outputMp3,
            new AudioEffectsSettings
            {
                Tempo = 1.25,
                Pitch = 0.9,
                BassGainDb = 4.0,
                Volume = 1.5,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 192
            },
            cancellationToken: ct);

        Assert.True(File.Exists(outputMp3));
        Assert.True(new FileInfo(outputMp3).Length > 0);
        Assert.InRange(rendered.Duration.TotalSeconds, 1.4, 1.8);

        var probed = await MediaProbe.ProbeOrThrowAsync(outputMp3, ct);
        Assert.InRange(probed.Duration.TotalSeconds, 1.4, 1.85);
    }

    [FfmpegFact]
    public async Task CutAsync_Mp3ToMp3_KeepAndRemoveStreamEndToEnd()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var inputMp3 = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "source.mp3", seconds: 3.0, ct);
        var trimmedMp3 = dir.GetFilePath("trimmed.mp3");
        var stitchedMp3 = dir.GetFilePath("stitched.mp3");

        var keptInfo = await AudioProcessor.CutAsync(
            inputMp3,
            trimmedMp3,
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.2,
                Mode = AudioCutMode.KeepSelection,
                FadeInSeconds = 0.1,
                FadeOutSeconds = 0.1,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 128
            },
            cancellationToken: ct);

        var removedInfo = await AudioProcessor.CutAsync(
            inputMp3,
            stitchedMp3,
            new AudioCutSettings
            {
                StartSeconds = 1.0,
                EndSeconds = 2.0,
                Mode = AudioCutMode.RemoveSelection,
                CrossfadeSeconds = 0.2,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 128
            },
            cancellationToken: ct);

        Assert.InRange(keptInfo.Duration.TotalSeconds, 1.1, 1.35);
        Assert.InRange(removedInfo.Duration.TotalSeconds, 1.65, 1.95);
        Assert.True(File.Exists(trimmedMp3));
        Assert.True(File.Exists(stitchedMp3));
    }

    [Fact]
    public async Task ProbeAsync_ReadsWaveMetadata()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, seconds: 2.0);

        var info = await MediaProbe.ProbeOrThrowAsync(input, ct);

        Assert.InRange(info.Duration.TotalSeconds, 1.9, 2.1);
    }

    [Fact]
    public async Task ProbeAsync_ReadsAiffAtCustomSampleRate()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteAiff(dir.RootPath, "custom48k.aiff", seconds: 1.0, sampleRate: 48_000);

        var info = await MediaProbe.ProbeOrThrowAsync(input, ct);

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
        var input = AudioTestFiles.WriteWave(dir.RootPath, "source.wav", seconds: 2.0);
        var output = dir.GetFilePath("out.wav");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            AudioProcessor.CutAsync(
                input,
                output,
                TestAudioData.WavCut(startSeconds: 5, endSeconds: 5),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task CutAsync_KeepSelection_WritesSubSecondTrimmedWav()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, "source.wav", seconds: 3.0);
        var output = dir.GetFilePath("trimmed.wav");

        var rendered = await AudioProcessor.CutAsync(
            input,
            output,
            TestAudioData.WavCut(0.5, 1.75, AudioCutMode.KeepSelection, fadeInSeconds: 0.1, fadeOutSeconds: 0.1),
            cancellationToken: ct);

        Assert.True(File.Exists(output));
        Assert.InRange(rendered.Duration.TotalSeconds, 1.2, 1.3);
        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.InRange(probed.Duration.TotalSeconds, 1.2, 1.3);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_WithCrossfade_WritesStitchedWav()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, "source.wav", seconds: 3.0);
        var output = dir.GetFilePath("stitched.wav");

        var rendered = await AudioProcessor.CutAsync(
            input,
            output,
            TestAudioData.WavCut(1.0, 2.0, AudioCutMode.RemoveSelection, crossfadeSeconds: 0.25),
            cancellationToken: ct);

        Assert.True(File.Exists(output));
        Assert.InRange(rendered.Duration.TotalSeconds, 1.7, 1.8);
        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.InRange(probed.Duration.TotalSeconds, 1.7, 1.8);
    }

    [Fact]
    public async Task CutAsync_RemoveSelection_CorrelatedFullScaleCrossfade_IsLimitedWithoutHardClipping()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        const int sampleRate = 44100;
        var inputPath = dir.GetFilePath("fullscale.wav");

        // Write 3 seconds of a full-scale 0.95 amplitude 440 Hz sine wave.
        // Removing [1.0s..2.0s] with a 0.25s equal-power crossfade mixes two in-phase
        // sine tails (cos + sin = sqrt(2) * 0.95 = 1.34) which would flat-top clip without a limiter.
        using (var writer = new WaveFileWriter(inputPath, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            var samples = new float[sampleRate * 3];
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = 0.95f * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
            }

            writer.WriteSamples(samples, 0, samples.Length);
        }

        var outputPath = dir.GetFilePath("limited-splice.wav");
        await AudioProcessor.CutAsync(
            inputPath,
            outputPath,
            TestAudioData.WavCut(1.0, 2.0, AudioCutMode.RemoveSelection, crossfadeSeconds: 0.25),
            cancellationToken: ct);

        using var reader = await AudioInput.OpenAsync(outputPath, cancellationToken: ct);
        var all = new List<float>();
        var chunk = new float[4096];
        int read;
        while ((read = reader.Read(chunk)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                all.Add(chunk[i]);
            }
        }

        Assert.All(all, sample => Assert.InRange(sample, -1.0f, 1.0f));

        // Inspect the midpoint of the crossfade (around 0.875s): with soft-knee limiting there
        // should be no flat-top runs of consecutive samples pegged at +/-0.999+.
        var midStart = (int)(0.80 * sampleRate);
        var midLength = (int)(0.15 * sampleRate);
        var consecutiveClipped = 0;
        var maxConsecutiveClipped = 0;
        for (var i = midStart; i < midStart + midLength && i < all.Count; i++)
        {
            if (MathF.Abs(all[i]) >= 0.999f)
            {
                consecutiveClipped++;
                maxConsecutiveClipped = Math.Max(maxConsecutiveClipped, consecutiveClipped);
            }
            else
            {
                consecutiveClipped = 0;
            }
        }

        Assert.True(
            maxConsecutiveClipped < 5,
            $"Expected limiter to prevent flat-top hard clipping across correlated splice, got {maxConsecutiveClipped} consecutive clipped samples.");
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

    [FfmpegFact]
    public async Task ApplyEffectsAsync_Mp3HitsFsLimit_Throws()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, "long180.wav", seconds: 180.0);
        var output = dir.GetFilePath("truncated.mp3");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            AudioProcessor.ApplyEffectsAsync(
                input,
                output,
                new AudioEffectsSettings
                {
                    OutputFormat = AudioOutputFormat.Mp3,
                    Mp3BitrateKbps = 320
                },
                new AudioProcessingOptions(MaxOutputBytes: 1),
                ct));
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_Mp3ViaF32le_PreservesDurationAndLevel()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        const int sampleRate = 44_100;
        const double durationSeconds = 2.0;
        const float amplitude = 0.501187f; // -6 dBFS
        var input = dir.GetFilePath("sine-minus6db.wav");
        using (var writer = new WaveFileWriter(input, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            var samples = new float[(int)(sampleRate * durationSeconds)];
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = amplitude * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
            }

            writer.WriteSamples(samples, 0, samples.Length);
        }

        var output = dir.GetFilePath("sine-minus6db.mp3");
        await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings
            {
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 192
            },
            cancellationToken: ct);

        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.InRange(Math.Abs(probed.Duration.TotalSeconds - durationSeconds), 0, 0.06);

        using var decoded = await AudioInput.OpenAsync(output, startOffset: null, cancellationToken: ct);
        var chunk = new float[4096];
        var peak = 0f;
        int read;
        while ((read = decoded.Read(chunk)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                peak = MathF.Max(peak, MathF.Abs(chunk[i]));
            }
        }

        var peakDb = 20.0 * Math.Log10(peak);
        Assert.InRange(peakDb, -6.3, -5.7);
    }

    [FfmpegTheory]
    [InlineData(AudioOutputFormat.Flac, 2, 44_100, 192, 44_100)]
    [InlineData(AudioOutputFormat.Opus, 2, 44_100, 256, 48_000)]
    [InlineData(AudioOutputFormat.Opus, 1, 44_100, 320, 48_000)]
    [InlineData(AudioOutputFormat.Opus, 2, 22_050, 192, 48_000)]
    [InlineData(AudioOutputFormat.M4a, 2, 44_100, 192, 44_100)]
    public async Task ApplyEffectsAsync_EncodesFlacOpusAndM4a(
        AudioOutputFormat format,
        int channels,
        int sourceSampleRate,
        int bitrateKbps,
        int expectedSampleRate)
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "input.wav", seconds: 1.5, sampleRate: sourceSampleRate, channels: channels);
        var output = dir.GetFilePath("output" + format.GetExtension());

        var info = await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings
            {
                OutputFormat = format,
                Mp3BitrateKbps = bitrateKbps
            },
            cancellationToken: ct);

        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 0);
        Assert.Equal(expectedSampleRate, info.SampleRateHz);
        Assert.Equal(channels, info.Channels);

        var probed = await MediaProbe.ProbeOrThrowAsync(output, ct);
        Assert.InRange(Math.Abs(probed.Duration.TotalSeconds - 1.5), 0, 0.1);
        Assert.Equal(expectedSampleRate, probed.SampleRateHz);
        Assert.Equal(channels, probed.Channels);
    }

    [FfmpegTheory]
    [InlineData(AudioOutputFormat.Mp3)]
    [InlineData(AudioOutputFormat.M4a)]
    [InlineData(AudioOutputFormat.Flac)]
    [InlineData(AudioOutputFormat.Opus)]
    public async Task ApplyEffectsAsync_WritesMetadataAndCoverArtForAllNonWavFormats(AudioOutputFormat format)
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "input.wav", seconds: 1.0, sampleRate: 44_100, channels: 2);
        var output = dir.GetFilePath("tagged" + format.GetExtension());
        var cover = new CoverArt(await CreateTestJpegBytesAsync(dir.RootPath, ct));
        const string expectedTitle = "Song \"A\" = 1 ; # тест";
        const string expectedArtist = @"Artist \ Name";

        await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings
            {
                OutputFormat = format,
                Mp3BitrateKbps = 192
            },
            new AudioProcessingOptions(
                Cover: cover,
                Metadata: new AudioMetadata(expectedTitle, expectedArtist)),
            ct);

        var probeJson = await RunFfprobeJsonAsync(output, ct);
        using var doc = System.Text.Json.JsonDocument.Parse(probeJson);

        // Opus stores tags on the audio stream; MP3/M4A/FLAC store them on format (or both).
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("format", out var fmt)
            && fmt.TryGetProperty("tags", out var fmtTags))
        {
            foreach (var prop in fmtTags.EnumerateObject())
            {
                tags[prop.Name] = prop.Value.GetString() ?? string.Empty;
            }
        }

        var hasAttachedPic = false;
        foreach (var stream in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (stream.TryGetProperty("tags", out var streamTags))
            {
                foreach (var prop in streamTags.EnumerateObject())
                {
                    tags.TryAdd(prop.Name, prop.Value.GetString() ?? string.Empty);
                }
            }

            if (stream.TryGetProperty("disposition", out var disp)
                && disp.TryGetProperty("attached_pic", out var pic)
                && pic.GetInt32() == 1)
            {
                hasAttachedPic = true;
            }
        }

        Assert.Equal(expectedTitle, tags.GetValueOrDefault("title"));
        Assert.Equal(expectedArtist, tags.GetValueOrDefault("artist"));
        Assert.True(hasAttachedPic, $"Expected attached_pic stream in {format} export.");
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_OpusWithTrailingBackslashTags_PreservesTagsAndCoverArt()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "input.wav", seconds: 1.0, sampleRate: 44_100, channels: 2);
        var output = dir.GetFilePath("trailing.opus");
        var cover = new CoverArt(await CreateTestJpegBytesAsync(dir.RootPath, ct));

        await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings { OutputFormat = AudioOutputFormat.Opus, Mp3BitrateKbps = 192 },
            new AudioProcessingOptions(
                Cover: cover,
                Metadata: new AudioMetadata(@"Song\", @"Artist\")),
            ct);

        var probeJson = await RunFfprobeJsonAsync(output, ct);
        using var doc = System.Text.Json.JsonDocument.Parse(probeJson);
        var streamTags = doc.RootElement.GetProperty("streams")[0].GetProperty("tags");
        Assert.Equal("Song", streamTags.GetProperty("title").GetString());
        Assert.Equal("Artist", streamTags.GetProperty("artist").GetString());
        Assert.Contains(
            doc.RootElement.GetProperty("streams").EnumerateArray(),
            s => s.TryGetProperty("disposition", out var d)
                && d.TryGetProperty("attached_pic", out var pic)
                && pic.GetInt32() == 1);
    }

    [Fact]
    public async Task ApplyEffectsAsync_WavSkipsMetadataAndCoverArtCleanly()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WritePcmWave(dir.RootPath, "input.wav", seconds: 0.5, sampleRate: 44_100, channels: 2);
        var output = dir.GetFilePath("plain.wav");

        var info = await AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings { OutputFormat = AudioOutputFormat.Wav },
            new AudioProcessingOptions(
                Cover: new CoverArt([0xFF, 0xD8, 0xFF, 0xD9]),
                Metadata: new AudioMetadata("Ignored Title", "Ignored Artist")),
            ct);

        Assert.True(File.Exists(output));
        Assert.InRange(info.Duration.TotalSeconds, 0.45, 0.55);
    }

    private static async Task<byte[]> CreateTestJpegBytesAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, $"cover-{Guid.NewGuid():N}.jpg");
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = FFMpegCore.GlobalFFOptions.GetFFMpegBinaryPath(FFMpegCore.GlobalFFOptions.Current),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-v", "error", "-y",
            "-f", "lavfi", "-i", "color=c=blue:s=160x160:d=1",
            "-frames:v", "1", "-c:v", "mjpeg", "-q:v", "4", path
        })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
        return await File.ReadAllBytesAsync(path, ct);
    }

    private static async Task<string> RunFfprobeJsonAsync(string filePath, CancellationToken ct)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = FFMpegCore.GlobalFFOptions.GetFFProbeBinaryPath(FFMpegCore.GlobalFFOptions.Current),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "-v", "error", "-show_format", "-show_streams", "-of", "json", filePath
        })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
        return stdout;
    }

    [FfmpegTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CutAsync_KeepSelection_VbrMp3_StartsAtExactSample(bool writeXing)
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = dir.GetFilePath(writeXing ? "vbr-xing.mp3" : "vbr-noxing.mp3");

        // 60 s VBR MP3 (-q:a 4) with a sharp 0.02 s 1 kHz click at t = 30.0 s over low background noise
        // (varying complexity so frame sizes fluctuate like real VBR music).
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = FFMpegCore.GlobalFFOptions.GetFFMpegBinaryPath(FFMpegCore.GlobalFFOptions.Current),
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[]
        {
            "-y", "-hide_banner", "-v", "error",
            "-f", "lavfi",
            "-i", "aevalsrc=if(between(t\\,30\\,30.02)\\,0.9*sin(2*PI*1000*t)\\,if(lt(t\\,20)\\,0\\,0.05*random(0))):s=44100:d=60",
            "-c:a", "libmp3lame", "-q:a", "4"
        })
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (!writeXing)
        {
            startInfo.ArgumentList.Add("-write_xing");
            startInfo.ArgumentList.Add("0");
        }

        startInfo.ArgumentList.Add(mp3Path);
        using (var proc = System.Diagnostics.Process.Start(startInfo)!)
        {
            var err = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            Assert.True(proc.ExitCode == 0, $"ffmpeg failed: {err}");
        }

        static async Task<double> FindClickTimeSecondsAsync(string path, AudioMediaInfo? knownInfo, CancellationToken token)
        {
            using var reader = await AudioInput.OpenAsync(path, knownMediaInfo: knownInfo, cancellationToken: token);
            var sr = reader.WaveFormat.SampleRate;
            var ch = reader.WaveFormat.Channels;
            var buf = new float[4096 * ch];
            long frameOffset = 0;
            long bestFrame = 0;
            var bestAbs = 0f;
            int read;
            while ((read = reader.Read(buf)) > 0)
            {
                var frames = read / ch;
                for (var f = 0; f < frames; f++)
                {
                    var v = MathF.Abs(buf[f * ch]);
                    if (v > bestAbs)
                    {
                        bestAbs = v;
                        bestFrame = frameOffset + f;
                    }
                }

                frameOffset += frames;
            }

            Assert.True(bestAbs > 0.3f, $"Expected clear click peak, got {bestAbs}.");
            return (double)bestFrame / sr;
        }

        var knownInfo = new AudioMediaInfo(TimeSpan.FromSeconds(60.0), 44_100, 1);
        var t0 = await FindClickTimeSecondsAsync(mp3Path, knownInfo, ct);

        var cutPath = dir.GetFilePath("cut.wav");
        await AudioProcessor.CutAsync(
            mp3Path,
            cutPath,
            TestAudioData.WavCut(startSeconds: 29.0, endSeconds: 31.0, AudioCutMode.KeepSelection),
            options: new AudioProcessingOptions(KnownSourceInfo: knownInfo),
            cancellationToken: ct);

        var clickInCut = await FindClickTimeSecondsAsync(cutPath, knownInfo: null, ct);
        var expected = t0 - 29.0;
        Assert.InRange(clickInCut, expected - 0.010, expected + 0.010);
    }

    [Fact]
    public async Task ApplyEffectsAsync_AndCutAsync_Wav_ReportMonotonicProgress()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var input = AudioTestFiles.WriteWave(dir.RootPath, "prog-in.wav", seconds: 2.0);
        var effectsOutput = dir.GetFilePath("prog-fx.wav");
        var cutOutput = dir.GetFilePath("prog-cut.wav");

        var fxReports = new List<AudioJobProgress>();
        var fxProgress = new SyncProgress(fxReports);
        await AudioProcessor.ApplyEffectsAsync(
            input,
            effectsOutput,
            TestAudioData.WavEffects(tempo: 1.0),
            new AudioProcessingOptions(
                ExpectedOutputDuration: TimeSpan.FromSeconds(2.0),
                Progress: fxProgress),
            ct);

        Assert.True(fxReports.Count >= 2);
        Assert.Equal("Rendering WAV", fxReports[0].Stage);
        Assert.True(fxReports[^1].Percent > 50);
        for (var i = 1; i < fxReports.Count; i++)
        {
            Assert.True(fxReports[i].Percent >= fxReports[i - 1].Percent);
        }

        var cutReports = new List<AudioJobProgress>();
        var cutProgress = new SyncProgress(cutReports);
        await AudioProcessor.CutAsync(
            input,
            cutOutput,
            TestAudioData.WavCut(0.2, 1.8),
            new AudioProcessingOptions(
                ExpectedOutputDuration: TimeSpan.FromSeconds(1.6),
                Progress: cutProgress),
            ct);

        Assert.True(cutReports.Count >= 2);
        Assert.Equal("Cutting WAV", cutReports[0].Stage);
        Assert.True(cutReports[^1].Percent > 50);
    }

    [Fact]
    public void CreateProgressCallback_UnknownExpectedDuration_ReportsIndeterminatePercent()
    {
        var reports = new List<AudioJobProgress>();
        var callback = AudioProcessor.CreateProgressCallback(
            new SyncProgress(reports),
            expectedDuration: null,
            AudioJobStages.EncodingMp3);

        Assert.Null(callback);
        var single = Assert.Single(reports);
        Assert.Null(single.Percent);
        Assert.Equal(AudioJobStages.EncodingMp3, single.Stage);
    }

    private sealed class SyncProgress(List<AudioJobProgress> sink) : IProgress<AudioJobProgress>
    {
        public void Report(AudioJobProgress value)
        {
            lock (sink)
            {
                sink.Add(value);
            }
        }
    }
}
