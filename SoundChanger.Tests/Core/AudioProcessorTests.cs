using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ConvertToMp3Async_InvalidInput_ScrubsFfmpegErrorAndCleansOutput()
    {
        FfmpegTestHelpers.SkipIfMissing();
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

        var defaultPipeline = AudioProcessor.BuildEffectsPipeline(source, AudioEffectsSettings.Default.Normalized());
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
    [InlineData(1.0, 1.0, 0.8, 0.0, 1.0)]
    [InlineData(1.0, 1.0, 1.0, -3.0, 1.0)]
    [InlineData(1.0, 1.0, 1.0, 0.0, 0.5)]
    public void BuildEffectsPipeline_AnyActiveStage_AppendsLimiter(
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
        }.Normalized();

        var pipeline = AudioProcessor.BuildEffectsPipeline(source, settings);

        Assert.IsType<LimiterSampleProvider>(pipeline);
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ApplyEffectsAsync_SixChannelPcmWav_DownmixesToStereo()
    {
        FfmpegTestHelpers.SkipIfMissing();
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ApplyEffectsAsync_Stereo96kWav_RendersAt48k()
    {
        FfmpegTestHelpers.SkipIfMissing();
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ConvertToMp3Async_Source37800Hz_SnapsTo32000()
    {
        FfmpegTestHelpers.SkipIfMissing();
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ApplyEffectsAsync_Mp3Output_Source37800Hz_MetadataMatchesFile()
    {
        FfmpegTestHelpers.SkipIfMissing();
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ApplyEffectsAsync_Mp3ToMp3_StreamsWithoutCreatingAnyTempWavs()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var inputMp3 = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "input.mp3", seconds: 2.0, ct);
        var outputMp3 = dir.GetFilePath("output.mp3");

        var tempFilesBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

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

        FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task CutAsync_Mp3ToMp3_KeepAndRemoveStreamWithoutCreatingTempWavs()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var inputMp3 = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "source.mp3", seconds: 3.0, ct);
        var trimmedMp3 = dir.GetFilePath("trimmed.mp3");
        var stitchedMp3 = dir.GetFilePath("stitched.mp3");

        var tempFilesBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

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

        FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);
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

        using var reader = await AudioInput.OpenAsync(outputPath, ct);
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

    [Fact]
    [RequiresFfmpeg]
    public async Task ApplyEffectsAsync_CancelledMidEncode_DeletesPartialOutputFile()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        // 15 s input slowed to 0.25x (~60 s output) takes long enough for FFmpeg to open
        // and write to the output file before cancellation fires mid-encode.
        var input = AudioTestFiles.WriteWave(dir.RootPath, "long.wav", seconds: 15.0);
        var output = dir.GetFilePath("cancelled.mp3");
        var tempFilesBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var encodeTask = AudioProcessor.ApplyEffectsAsync(
            input,
            output,
            new AudioEffectsSettings
            {
                Tempo = 0.25,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 192
            },
            cancellationToken: cts.Token);

        // Wait until FFmpeg has actually created the partial output file on disk, then cancel mid-stream.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!encodeTask.IsCompleted && DateTime.UtcNow < deadline)
        {
            if (File.Exists(output) && new FileInfo(output).Length > 0)
            {
                cts.Cancel();
                break;
            }

            await Task.Delay(15, ct);
        }

        Assert.True(cts.IsCancellationRequested, "Expected FFmpeg to create partial output before finishing so cancellation runs mid-encode.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encodeTask);
        Assert.False(File.Exists(output));
        FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);
    }

    [Fact]
    public async Task SampleProviderPipeSource_BrokenDownstreamPipe_ExitsCleanlyWithoutMaskingFfmpegExit()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        var source = new ArraySampleProvider(new float[44100 * 2], format);
        var pipeSource = new SampleProviderPipeSource(source);
        await using var brokenPipe = new BrokenPipeStream(failAfterWrites: 1);

        // Broken pipe without cancellation exits cleanly so FFMpegCore can report the child process exit code/stderr.
        await pipeSource.WriteAsync(brokenPipe, TestContext.Current.CancellationToken);
        Assert.Equal(2, brokenPipe.WriteCalls);
    }

    [Fact]
    public async Task SampleProviderPipeSource_SourceReadError_StillPropagates()
    {
        var pipeSource = new SampleProviderPipeSource(new FailingSampleProvider());
        await using var sink = new MemoryStream();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pipeSource.WriteAsync(sink, TestContext.Current.CancellationToken));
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

    private sealed class BrokenPipeStream(int failAfterWrites) : Stream
    {
        public int WriteCalls { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get; set; }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            if (WriteCalls > failAfterWrites)
            {
                throw new IOException("Pipe is broken.");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingSampleProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

        public int Read(Span<float> buffer) => throw new InvalidOperationException("Upstream decode failed.");
    }
}
