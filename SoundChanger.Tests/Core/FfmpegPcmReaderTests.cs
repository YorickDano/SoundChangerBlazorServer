using System.Diagnostics;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class FfmpegPcmReaderTests
{
    [FfmpegFact]
    public async Task Dispose_MidRead_KillsProcess()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateToneMp3Async(dir.GetFilePath("long.mp3"), durationSeconds: 60, ct);

        FfmpegPcmReader reader;
        using (reader = FfmpegPcmReader.Start(
            mp3Path,
            probedSampleRateHz: 44_100,
            probedChannels: 2,
            probedDuration: TimeSpan.FromSeconds(60),
            cancellationToken: ct))
        {
            var buffer = new float[2048];
            Assert.True(reader.Read(buffer) > 0);
        }

        Assert.True(reader.ProcessHasExited);
    }

    [FfmpegFact]
    public async Task Read_AfterCancellation_ThrowsAndKillsProcess()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateToneMp3Async(dir.GetFilePath("cancel.mp3"), durationSeconds: 60, ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var reader = FfmpegPcmReader.Start(
            mp3Path,
            probedSampleRateHz: 44_100,
            probedChannels: 2,
            probedDuration: TimeSpan.FromSeconds(60),
            cancellationToken: cts.Token);

        var buffer = new float[2048];
        Assert.True(reader.Read(buffer) > 0);

        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => reader.Read(buffer));

        var sw = Stopwatch.StartNew();
        while (!reader.ProcessHasExited && sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(15, ct);
        }

        Assert.True(reader.ProcessHasExited);
    }

    [FfmpegFact]
    public void CorruptInput_NonZeroExit_ThrowsInvalidOperationWithoutFullPath()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;

        // Valid RIFF/WAVE header followed by garbage payload so FFmpeg exits non-zero.
        var payload = new byte[128];
        "RIFF"u8.CopyTo(payload);
        "WAVE"u8.CopyTo(payload.AsSpan(8));
        Array.Fill(payload, (byte)0xFF, 12, payload.Length - 12);
        var corruptPath = dir.WriteBytes("corrupt-input.wav", payload);

        using var reader = FfmpegPcmReader.Start(
            corruptPath,
            probedSampleRateHz: 44_100,
            probedChannels: 1,
            probedDuration: TimeSpan.FromSeconds(1),
            cancellationToken: ct);

        var ex = Assert.Throws<InvalidOperationException>(() => reader.ReadAll());
        Assert.DoesNotContain(dir.RootPath, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(corruptPath, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [FfmpegFact]
    public async Task Start_MaxDurationShorterThanStream_ThrowsTrackTooLongAndKills()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateToneMp3Async(dir.GetFilePath("ten-seconds.mp3"), durationSeconds: 10, ct);

        FfmpegPcmReader reader;
        using (reader = FfmpegPcmReader.Start(
            mp3Path,
            probedSampleRateHz: 44_100,
            probedChannels: 2,
            probedDuration: TimeSpan.FromSeconds(10),
            maxDuration: TimeSpan.FromSeconds(2),
            cancellationToken: ct))
        {
            var ex = Assert.Throws<UserFacingException>(() => reader.ReadAll());
            Assert.Contains("tracks up to", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(reader.ProcessHasExited);
        }

        Assert.True(reader.ProcessHasExited);
    }

    [FfmpegFact]
    public async Task ApplyEffects_OutputLongerThanLimit_ThrowsAndDeletesStagedOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var source = testWs.AddWaveTrack("short.wav", seconds: 1.5, populateDuration: true);
        string? stagedOutputPath = null;

        var template = new AudioFile
        {
            FileNameWithoutExtension = "too-long",
            Extension = ".mp3",
            Title = "Too Long",
            Kind = AudioFileKind.Effect
        };

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.UserWorkspace.WriteNewFileAsync(
                new SoundChanger.Core.Tenancy.WriteRequest(
                    template,
                    EstimatedBytes: 64 * 1024,
                    JobKind: SoundChanger.Core.Jobs.AudioJobKind.Processing,
                    Produce: async (staging, token) =>
                    {
                        stagedOutputPath = Path.Combine(staging.DirectoryPath, "too-long.mp3");
                        var info = await AudioProcessor.ApplyEffectsAsync(
                            source.FullPath,
                            stagedOutputPath,
                            new AudioEffectsSettings
                            {
                                Tempo = 0.5,
                                OutputFormat = AudioOutputFormat.Mp3,
                                Mp3BitrateKbps = 128
                            },
                            new AudioProcessingOptions(
                                MaxInputDuration: TimeSpan.FromSeconds(10),
                                MaxOutputDuration: TimeSpan.FromSeconds(1)),
                            cancellationToken: token);
                        return new SoundChanger.Core.Tenancy.ProducedFile(stagedOutputPath, info);
                    }),
                ct));

        Assert.Contains("outputs up to", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(stagedOutputPath);
        Assert.False(File.Exists(stagedOutputPath));
        Assert.Empty(Directory.GetFiles(testWs.RootPath, "*.mp3", SearchOption.AllDirectories));
    }
}
