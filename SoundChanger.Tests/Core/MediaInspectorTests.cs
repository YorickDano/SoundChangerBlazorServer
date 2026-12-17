using SoundChanger.Core.Audio;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class MediaInspectorTests
{
    [Theory]
    [InlineData("playlist.m3u8")]
    [InlineData("disguised.mp3")]
    public async Task InspectAsync_RejectsHlsPlaylist(string fileName)
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var path = dir.WriteText(fileName, FfmpegTestHelpers.SampleHlsPlaylist);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaInspector.InspectAsync(path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("concat.txt", "http://127.0.0.1:9999/secret.wav")]
    [InlineData("concat.mp3", "/etc/passwd")]
    public async Task InspectAsync_RejectsFfconcat(string fileName, string target)
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var path = dir.WriteText(fileName, FfmpegTestHelpers.BuildFfconcatPayload(target));

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaInspector.InspectAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InspectAsync_RejectsPlainTextFileNamedMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var path = dir.WriteText("song.mp3", "not actually an audio file");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaInspector.InspectAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InspectAsync_RejectsVideoOnlyMp4()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp4Path = await FfmpegTestHelpers.CreateVideoOnlyMp4Async(dir.GetFilePath("video-only.mp4"), ct);

        await Assert.ThrowsAsync<UserFacingException>(() => MediaInspector.InspectAsync(mp4Path, ct));
    }

    [Fact]
    public async Task InspectAsync_IdentifiesValidMp3AsKeepAsMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "valid.mp3", seconds: 0.5, ct);
        var stagedPath = dir.GetFilePath("valid.upload");
        File.Move(mp3Path, stagedPath);

        var result = await MediaInspector.InspectAsync(stagedPath, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task InspectAsync_IdentifiesValidPcmWavAsKeepAsWav()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var wavPath = AudioTestFiles.WriteWave(dir.RootPath, "valid.upload", seconds: 0.5);

        var result = await MediaInspector.InspectAsync(wavPath, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsWav, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task InspectAsync_IdentifiesMislabelledFlacAsTranscodeToMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var flacAsMp3Path = await FfmpegTestHelpers.CreateFlacFromWaveAsync(
            dir.RootPath,
            "mislabelled.mp3",
            seconds: 0.5,
            ct);

        var result = await MediaInspector.InspectAsync(flacAsMp3Path, ct);

        Assert.Equal(MediaUploadDisposition.TranscodeToMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }
}
