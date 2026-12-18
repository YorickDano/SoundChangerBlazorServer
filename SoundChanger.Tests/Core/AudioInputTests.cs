using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class AudioInputTests
{
    [Fact]
    public async Task OpenAsync_ReadsPcm16WaveDirectlyAsIeeeFloat()
    {
        using var dir = new TestDirectory();
        var path = WriteStereoPcm16Wave(dir.GetFilePath("pcm16.wav"), new WaveFormat(44100, 16, 2));

        using var input = await AudioInput.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(32, input.WaveFormat.BitsPerSample);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(2, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.99, 1.01);

        var buffer = new float[1024];
        var read = input.Read(buffer);
        Assert.True(read > 0);
        Assert.Contains(buffer[..read], sample => Math.Abs(sample) > 0.01f);
    }

    [Fact]
    public async Task OpenAsync_ReadsIeeeFloatWaveDirectly()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath, "float32.wav", seconds: 0.5);

        using var input = await AudioInput.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(1, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.49, 0.51);
    }

    [Fact]
    public async Task OpenAsync_ReadsExtensiblePcmWaveDirectly()
    {
        using var dir = new TestDirectory();
        var path = WriteStereoPcm16Wave(dir.GetFilePath("extensible-pcm16.wav"), new WaveFormatExtensible(44100, 16, 2));

        using var input = await AudioInput.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(2, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.99, 1.01);
    }

    [Fact]
    public async Task OpenAsync_ReadsAiffDirectly()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteAiff(dir.RootPath, "sample.aiff", seconds: 0.75);

        using var input = await AudioInput.OpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(1, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.74, 0.76);
    }

    [Fact]
    public async Task OpenAsync_DirectWaveWithStartOffset_SeeksWithoutReadingPrefix()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath, "seek.wav", seconds: 2.0);

        using var input = await AudioInput.OpenAsync(
            path,
            startOffset: TimeSpan.FromSeconds(1.25),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.InRange(input.ActualStartOffset.TotalSeconds, 1.24, 1.26);

        var totalRead = 0;
        var buffer = new float[4096];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            totalRead += read;
        }

        var remainingSeconds = (double)totalRead / (input.WaveFormat.SampleRate * input.WaveFormat.Channels);
        Assert.InRange(remainingSeconds, 0.73, 0.77);
    }

    [Fact]
    public async Task OpenAsync_CancelledToken_ThrowsOperationCanceledException()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => AudioInput.OpenAsync(path, cts.Token));
    }

    [Fact]
    public async Task OpenAsync_MissingFile_ThrowsFileNotFoundException()
    {
        using var dir = new TestDirectory();

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            AudioInput.OpenAsync(dir.GetFilePath("does-not-exist.wav"), TestContext.Current.CancellationToken));
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task OpenAsync_CompressedMp3AndRenamedWav_StreamsViaPipeWithoutCreatingTempWavs()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var sourceWav = WriteStereoPcm16Wave(dir.GetFilePath("source.wav"), new WaveFormat(44100, 16, 2));
        var mp3Path = dir.GetFilePath("encoded.mp3");
        await AudioProcessor.ConvertToMp3Async(sourceWav, mp3Path, bitrateKbps: 128, cancellationToken: ct);

        var renamedWavPath = dir.GetFilePath("actually-mp3.wav");
        File.Copy(mp3Path, renamedWavPath);

        foreach (var path in new[] { mp3Path, renamedWavPath })
        {
            var tempFilesBefore = FfmpegTestHelpers.SnapshotSoundChangerTempWavs();

            using (var input = await AudioInput.OpenAsync(path, ct))
            {
                Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
                Assert.Equal(44100, input.WaveFormat.SampleRate);
                Assert.Equal(2, input.WaveFormat.Channels);
                Assert.InRange(input.TotalTime.TotalSeconds, 0.9, 1.15);

                // Verify zero temp WAV files exist even while streaming is active.
                FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);

                var buffer = new float[2048];
                var totalRead = 0;
                var hasSignal = false;
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    Assert.Equal(0, read % input.WaveFormat.Channels);
                    totalRead += read;
                    if (!hasSignal && buffer[..read].ToArray().Any(sample => Math.Abs(sample) > 0.01f))
                    {
                        hasSignal = true;
                    }
                }

                Assert.True(totalRead > 0);
                Assert.True(hasSignal);
            }

            FfmpegTestHelpers.AssertNoNewTempWavs(tempFilesBefore);
        }
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task OpenAsync_StreamingMp3Cancellation_StopsCleanlyAndThrowsOperationCanceled()
    {
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "cancel.mp3", seconds: 3.0, ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var input = await AudioInput.OpenAsync(mp3Path, cts.Token);

        var buffer = new float[1024];
        Assert.True(input.Read(buffer) > 0);

        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => input.Read(buffer));
    }

    private static string WriteStereoPcm16Wave(string path, WaveFormat format)
    {
        using var writer = new WaveFileWriter(path, format);
        var pcm = new short[format.SampleRate * format.Channels];
        for (var i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / format.SampleRate) * 16000);
        }

        writer.WriteSamples(pcm, 0, pcm.Length);
        return path;
    }
}
