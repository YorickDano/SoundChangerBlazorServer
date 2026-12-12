using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Options;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Core;

public class AudioInputTests
{
    [Fact]
    public void Open_ReadsPcm16WaveDirectlyAsIeeeFloat()
    {
        using var temp = new TempDirectory();
        var path = WriteStereoPcm16Wave(temp.File("pcm16.wav"), new WaveFormat(44100, 16, 2));

        using var input = AudioInput.Open(path, TestContext.Current.CancellationToken);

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
    public void Open_ReadsIeeeFloatWaveDirectly()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path, "float32.wav", seconds: 0.5);

        using var input = AudioInput.Open(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(1, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.49, 0.51);
    }

    [Fact]
    public void Open_ReadsExtensiblePcmWaveDirectly()
    {
        using var temp = new TempDirectory();
        var path = WriteStereoPcm16Wave(temp.File("extensible-pcm16.wav"), new WaveFormatExtensible(44100, 16, 2));

        using var input = AudioInput.Open(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(2, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.99, 1.01);
    }

    [Fact]
    public void Open_ReadsAiffDirectly()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateAiff(temp.Path, "sample.aiff", seconds: 0.75);

        using var input = AudioInput.Open(path, TestContext.Current.CancellationToken);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
        Assert.Equal(44100, input.WaveFormat.SampleRate);
        Assert.Equal(1, input.WaveFormat.Channels);
        Assert.InRange(input.TotalTime.TotalSeconds, 0.74, 0.76);
    }

    [Fact]
    public void Open_CancelledToken_ThrowsOperationCanceledException()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => AudioInput.Open(path, cts.Token));
    }

    [Fact]
    public void Open_MissingFile_ThrowsFileNotFoundException()
    {
        using var temp = new TempDirectory();

        Assert.Throws<FileNotFoundException>(() =>
            AudioInput.Open(temp.File("does-not-exist.wav"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Open_CompressedMp3AndRenamedWav_DecodesViaFFmpegAndCleansUpTempFile()
    {
        if (ExternalToolsStartupCheck.FindMissingTools(new ExternalToolsOptions()).Contains("ffmpeg"))
        {
            Assert.Skip("ffmpeg is not available on PATH in this environment.");
        }

        using var temp = new TempDirectory();
        var ct = TestContext.Current.CancellationToken;
        var sourceWav = WriteStereoPcm16Wave(temp.File("source.wav"), new WaveFormat(44100, 16, 2));
        var mp3Path = temp.File("encoded.mp3");
        await AudioProcessor.ConvertToMp3Async(sourceWav, mp3Path, bitrate: 128, cancellationToken: ct);

        var renamedWavPath = temp.File("actually-mp3.wav");
        File.Copy(mp3Path, renamedWavPath);

        foreach (var path in new[] { mp3Path, renamedWavPath })
        {
            var tempFilesBefore = Directory.GetFiles(Path.GetTempPath(), "soundchanger-input-*.wav")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            using (var input = AudioInput.Open(path, ct))
            {
                Assert.Equal(WaveFormatEncoding.IeeeFloat, input.WaveFormat.Encoding);
                Assert.Equal(44100, input.WaveFormat.SampleRate);
                Assert.Equal(2, input.WaveFormat.Channels);
                Assert.InRange(input.TotalTime.TotalSeconds, 0.9, 1.15);

                var buffer = new float[2048];
                var read = input.Read(buffer);
                Assert.True(read > 0);
                Assert.Contains(buffer[..read], sample => Math.Abs(sample) > 0.01f);
            }

            var leftoverTempFiles = Directory.GetFiles(Path.GetTempPath(), "soundchanger-input-*.wav")
                .Where(file => !tempFilesBefore.Contains(file))
                .ToList();
            Assert.Empty(leftoverTempFiles);
        }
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
