using SoundChanger.Core.Audio;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class MediaProbeTests
{
    [Fact]
    public void SafeInputArgs_IncludesProtocolFormatAndCodecWhitelistsWithoutObscureDemuxers()
    {
        Assert.Contains("-protocol_whitelist file", MediaProbe.SafeInputArgs, StringComparison.Ordinal);
        Assert.Contains("-format_whitelist ", MediaProbe.SafeInputArgs, StringComparison.Ordinal);
        Assert.Contains("-codec_whitelist ", MediaProbe.SafeInputArgs, StringComparison.Ordinal);

        Assert.DoesNotContain("asf", MediaProbe.AllowedFormatWhitelist, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wv", MediaProbe.AllowedFormatWhitelist, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ape", MediaProbe.AllowedFormatWhitelist, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("amr", MediaProbe.AllowedFormatWhitelist, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProbeArgs_AllowCoverArtDecoders_DecodeArgsStayAudioOnly()
    {
        Assert.Contains("-protocol_whitelist file", MediaProbe.ProbeArgs, StringComparison.Ordinal);
        Assert.Contains("-format_whitelist ", MediaProbe.ProbeArgs, StringComparison.Ordinal);
        Assert.Contains("-codec_whitelist ", MediaProbe.ProbeArgs, StringComparison.Ordinal);
        Assert.Contains("mjpeg", MediaProbe.ProbeArgs, StringComparison.Ordinal);
        Assert.Contains("png", MediaProbe.ProbeArgs, StringComparison.Ordinal);
        Assert.Contains("bmp", MediaProbe.ProbeArgs, StringComparison.Ordinal);

        Assert.DoesNotContain("mjpeg", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("png", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bmp", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);

        Assert.All(MediaProbe.SafeInputArguments, arg =>
        {
            Assert.DoesNotContain("mjpeg", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("png", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bmp", arg, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("pcm_u8", MediaUploadDisposition.KeepAsWav)]
    [InlineData("pcm_s16le", MediaUploadDisposition.KeepAsWav)]
    [InlineData("pcm_s24le", MediaUploadDisposition.KeepAsWav)]
    [InlineData("pcm_s32le", MediaUploadDisposition.KeepAsWav)]
    [InlineData("pcm_f32le", MediaUploadDisposition.KeepAsWav)]
    [InlineData("pcm_alaw", MediaUploadDisposition.TranscodeToMp3)]
    [InlineData("pcm_mulaw", MediaUploadDisposition.TranscodeToMp3)]
    [InlineData("pcm_f64le", MediaUploadDisposition.TranscodeToMp3)]
    [InlineData("pcm_s64le", MediaUploadDisposition.TranscodeToMp3)]
    [InlineData("pcm_s16be", MediaUploadDisposition.TranscodeToMp3)]
    public void ResolveDisposition_WhitelistsOnlyDirectBrowserAndNaudioWavCodecs(
        string codec,
        MediaUploadDisposition expected)
    {
        var disposition = MediaProbe.ResolveDisposition("wav", codec);
        Assert.Equal(expected, disposition);
    }

    [Theory]
    [InlineData("playlist.m3u8")]
    [InlineData("disguised.mp3")]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_RejectsHlsPlaylist(string fileName)
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var path = dir.WriteText(fileName, FfmpegTestHelpers.SampleHlsPlaylist);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("concat.txt", "http://127.0.0.1:9999/secret.wav")]
    [InlineData("concat.mp3", "/etc/passwd")]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_RejectsFfconcat(string fileName, string target)
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var path = dir.WriteText(fileName, FfmpegTestHelpers.BuildFfconcatPayload(target));

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_RejectsPlainTextFileNamedMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var path = dir.WriteText("song.mp3", "not actually an audio file");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_RejectsVideoOnlyMp4()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp4Path = await FfmpegTestHelpers.CreateVideoOnlyMp4Async(dir.GetFilePath("video-only.mp4"), ct);

        await Assert.ThrowsAsync<UserFacingException>(() => MediaProbe.InspectUploadAsync(mp4Path, ct));
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_IdentifiesValidMp3AsKeepAsMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "valid.mp3", seconds: 0.5, ct);
        var stagedPath = dir.GetFilePath("valid.upload");
        File.Move(mp3Path, stagedPath);

        var result = await MediaProbe.InspectUploadAsync(stagedPath, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_IdentifiesValidPcmWavAsKeepAsWav()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var wavPath = AudioTestFiles.WriteWave(dir.RootPath, "valid.upload", seconds: 0.5);

        var result = await MediaProbe.InspectUploadAsync(wavPath, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsWav, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_IdentifiesAlawAndFloat64WavAsTranscodeToMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;

        foreach (var codec in new[] { "pcm_alaw", "pcm_f64le" })
        {
            var wavPath = await FfmpegTestHelpers.CreateEncodedWavFromWaveAsync(
                dir.RootPath,
                $"{codec}.upload",
                codec,
                seconds: 0.5,
                ct);

            var result = await MediaProbe.InspectUploadAsync(wavPath, ct);

            Assert.Equal(MediaUploadDisposition.TranscodeToMp3, result.Disposition);
            Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
        }
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_IdentifiesMislabelledFlacAsTranscodeToMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var flacAsMp3Path = await FfmpegTestHelpers.CreateFlacFromWaveAsync(
            dir.RootPath,
            "mislabelled.mp3",
            seconds: 0.5,
            ct);

        var result = await MediaProbe.InspectUploadAsync(flacAsMp3Path, ct);

        Assert.Equal(MediaUploadDisposition.TranscodeToMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task VerifyMp3DurationAsync_AndStreamingDecode_RejectForgedXingDuration()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;

        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "real4s.mp3", seconds: 4.0, ct);
        var bytes = await File.ReadAllBytesAsync(mp3Path, ct);
        Assert.True(FfmpegTestHelpers.TryForgeXingFrameCount(bytes, claimedFrames: 38)); // ~1.0 s header for 4.0 s audio
        var forgedPath = dir.GetFilePath("forged.mp3");
        await File.WriteAllBytesAsync(forgedPath, bytes, ct);

        var inspection = await MediaProbe.InspectUploadAsync(forgedPath, ct);
        Assert.InRange(inspection.MediaInfo.Duration.TotalSeconds, 0.8, 1.2);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.VerifyMp3DurationAsync(
                forgedPath,
                inspection.MediaInfo.Duration,
                TimeSpan.FromMinutes(30),
                ct));

        // Even if bypassed into streaming decode, FfmpegPcmReader detects >5% duration deviation and fails closed.
        await Assert.ThrowsAsync<UserFacingException>(async () =>
        {
            using var reader = await AudioInput.OpenAsync(forgedPath, ct);
            var buf = new float[4096];
            while (reader.Read(buf) > 0)
            {
            }
        });
    }

    [Theory]
    [InlineData("png")]
    [InlineData("mjpeg")]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_Mp3WithCoverArt_KeepsAsMp3(string imageCodec)
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            $"cover-{imageCodec}.mp3",
            audioCodec: "libmp3lame",
            imageCodec: imageCodec,
            forceFormat: null,
            ct);

        var result = await MediaProbe.InspectUploadAsync(mp3Path, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.InRange(result.MediaInfo.Duration.TotalSeconds, 0.85, 1.15);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_FlacWithCoverArt_TranscodesToMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var flacPath = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            "cover.flac",
            audioCodec: "flac",
            imageCodec: "png",
            forceFormat: null,
            ct);

        var result = await MediaProbe.InspectUploadAsync(flacPath, ct);

        Assert.Equal(MediaUploadDisposition.TranscodeToMp3, result.Disposition);
        Assert.InRange(result.MediaInfo.Duration.TotalSeconds, 0.85, 1.15);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task InspectUploadAsync_M4aWithCoverArt_TranscodesToMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var m4aPath = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            "cover.m4a",
            audioCodec: "aac",
            imageCodec: "mjpeg",
            forceFormat: "ipod",
            ct);

        var result = await MediaProbe.InspectUploadAsync(m4aPath, ct);

        Assert.Equal(MediaUploadDisposition.TranscodeToMp3, result.Disposition);
        Assert.InRange(result.MediaInfo.Duration.TotalSeconds, 0.85, 1.15);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task ProbeAsync_Mp3WithCoverArt_ReturnsInfo()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            "probe-cover.mp3",
            audioCodec: "libmp3lame",
            imageCodec: "png",
            forceFormat: null,
            ct);

        var info = await MediaProbe.ProbeAsync(mp3Path, ct);

        Assert.NotNull(info);
        Assert.InRange(info.Value.Duration.TotalSeconds, 0.85, 1.15);
        Assert.True(info.Value.SampleRateHz > 0);
        Assert.True(info.Value.Channels > 0);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task VerifyMp3DurationAsync_Mp3WithCoverArt_Passes()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            "verify-cover.mp3",
            audioCodec: "libmp3lame",
            imageCodec: "png",
            forceFormat: null,
            ct);

        var inspection = await MediaProbe.InspectUploadAsync(mp3Path, ct);
        var actualDuration = await MediaProbe.VerifyMp3DurationAsync(
            mp3Path,
            inspection.MediaInfo.Duration,
            TimeSpan.FromMinutes(30),
            ct);

        Assert.InRange(actualDuration.TotalSeconds, 0.85, 1.15);

        using var reader = await AudioInput.OpenAsync(mp3Path, ct);
        var buffer = new float[4096];
        var totalRead = 0;
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            totalRead += read;
        }

        Assert.True(totalRead > 0);
    }
}
