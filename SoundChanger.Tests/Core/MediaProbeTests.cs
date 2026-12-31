using SoundChanger.Tests.Testing.Attributes;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class MediaProbeTests
{
    [Fact]
    public void SafeInputArguments_EqualSplitOfString()
    {
        Assert.Equal(MediaProbe.SafeInputArgs.Split(' '), MediaProbe.SafeInputArguments);
    }

    [Fact]
    public void CreateHardenedInputStartInfo_HasWhitelistAndAudioMap()
    {
        var startInfo = FfmpegProcessHelper.CreateHardenedInputStartInfo("sample.mp3");
        var joined = string.Join(' ', startInfo.ArgumentList);

        Assert.Contains(MediaProbe.SafeInputArgs, joined, StringComparison.Ordinal);
        Assert.Contains("-vn -sn -dn -map 0:a:0", joined, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildConvertToMp3Arguments_HasSafeInputArgsAndTFs()
    {
        var encoding = new Mp3Encoding(
            BitrateKbps: 192,
            Channels: 2,
            SampleRateHz: 44_100,
            MaxDuration: TimeSpan.FromSeconds(30),
            MaxBytes: 5_000_000,
            MapFirstAudio: true);

        var processor = AudioProcessor.BuildConvertToMp3Arguments("in.flac", "out.mp3", encoding);
        var args = processor.Arguments;

        Assert.Contains(MediaProbe.SafeInputArgs, args, StringComparison.Ordinal);
        Assert.Contains("-vn -sn -dn -map 0:a:0", args, StringComparison.Ordinal);
        Assert.Contains("-t 30.5", args, StringComparison.Ordinal);
        Assert.Contains("-fs 5000000", args, StringComparison.Ordinal);
    }

    [Fact]
    public void ComputeBoundedDurationCapSeconds_UsesSharedTolerance()
    {
        var expected = TimeSpan.FromSeconds(10.0);
        var cap = FfmpegProcessHelper.ComputeBoundedDurationCapSeconds(
            expectedDuration: expected,
            maxDuration: TimeSpan.FromMinutes(30),
            fallbackMaxDuration: AudioProcessor.DefaultMaxOutputDuration);

        var expectedCap = MediaProbe.MaxAllowedDurationSeconds(expected) + MediaProbe.FfmpegCapMarginSeconds;
        Assert.Equal(expectedCap, cap, precision: 6);
    }

    [FfmpegFact]
    public async Task Decode_LongerThanMax_ThrowsTrackTooLongAtEof()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "five-seconds.mp3", seconds: 5.0, ct);

        var ex = await Assert.ThrowsAsync<UserFacingException>(async () =>
        {
            using var reader = await AudioInput.OpenAsync(
                mp3Path,
                startOffset: null,
                maxDuration: TimeSpan.FromSeconds(2.0),
                knownMediaInfo: null,
                cancellationToken: ct);
            var buffer = new float[4096];
            while (reader.Read(buffer) > 0)
            {
            }
        });

        Assert.Contains("tracks up to", ex.Message, StringComparison.Ordinal);
    }

    [FfmpegFact]
    public async Task RunToCompletionAsync_Cancelled_KillsProcess()
    {
        var ct = TestContext.Current.CancellationToken;
        var startInfo = new ProcessStartInfo
        {
            FileName = FFMpegCore.GlobalFFOptions.GetFFMpegBinaryPath(FFMpegCore.GlobalFFOptions.Current),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("lavfi");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("anullsrc");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("null");
        startInfo.ArgumentList.Add("-");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FfmpegProcessHelper.RunToCompletionAsync(
                startInfo,
                static (stdout, token) => stdout.ReadToEndAsync(token),
                cts.Token));
    }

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
        var probeArgsJoined = string.Join(' ', MediaProbe.ProbeArguments);
        Assert.Contains("-protocol_whitelist file", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("-format_whitelist ", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("-codec_whitelist ", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("mjpeg", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("png", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("bmp", probeArgsJoined, StringComparison.Ordinal);
        foreach (var codec in new[] { "gif", "webp" })
        {
            Assert.Contains(codec, probeArgsJoined, StringComparison.Ordinal);
            Assert.DoesNotContain(codec, MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("-max_pixels 16777216", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("-max_streams 8", probeArgsJoined, StringComparison.Ordinal);
        Assert.Contains("-max_alloc 67108864", probeArgsJoined, StringComparison.Ordinal);

        Assert.DoesNotContain("mjpeg", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("png", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bmp", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-max_pixels", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-max_streams", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-max_alloc", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);

        Assert.All(MediaProbe.SafeInputArguments, arg =>
        {
            Assert.DoesNotContain("mjpeg", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("png", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bmp", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("-max_pixels", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("-max_streams", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("-max_alloc", arg, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("video", 0, false)]
    [InlineData("subtitle", 0, false)]
    [InlineData("video", 1, true)]
    public void NativeAudio_AllowsCoverButRejectsVideoAndSubtitles(string stream, int attached, bool valid)
    {
        var result = MediaProbe.ParseProbeOutput($$$"""
            {"format":{"format_name":"mov,mp4,m4a","duration":"1.0"},
             "streams":[{"codec_type":"audio","index":0,"codec_name":"aac"},
                        {"index":1,"codec_type":"{{{stream}}}","width":32,"height":32,
                         "disposition":{"attached_pic":{{{attached}}}}}]}
            """);
        Assert.Equal(valid, MediaProbe.TryExtractMediaInfo(result, out _));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, 3)]
    public void SelectCoverStream_OnlyFirstUsableAttachedPicture(int attached, int? expected)
    {
        var result = MediaProbe.ParseProbeOutput($$$"""
            {"streams":[{"codec_type":"audio","index":0},
                        {"index":1,"width":32,"height":32,"disposition":{"attached_pic":0}},
                        {"index":2,"width":0,"height":32,"disposition":{"attached_pic":1}},
                        {"index":3,"width":32,"height":32,"disposition":{"attached_pic":{{{attached}}}}},
                        {"index":4,"width":32,"height":32,"disposition":{"attached_pic":{{{attached}}}}}]}
            """);
        Assert.Equal(expected, result.CoverStreamIndex);
    }

    [FfmpegTheory]
    [InlineData("gif")]
    [InlineData("webp")]
    public async Task InspectUploadAsync_GifOrWebpCover_KeepsAsMp3(string codec)
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var path = await FfmpegTestHelpers.CreateMp3WithPictureAsync(dir.RootPath, codec, ct);
        var result = await MediaProbe.InspectUploadAsync(path, ct);
        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.NotNull(result.CoverStreamIndex);
    }

    [Fact]
    public void ProbeArguments_RequestOnlyNeededFields()
    {
        Assert.Contains("-show_entries", MediaProbe.ProbeArguments);
        Assert.Contains("-max_pixels", MediaProbe.ProbeArguments);
        Assert.Contains("16777216", MediaProbe.ProbeArguments);
        Assert.Contains("-max_streams", MediaProbe.ProbeArguments);
        Assert.Contains("8", MediaProbe.ProbeArguments);
        Assert.Contains("-max_alloc", MediaProbe.ProbeArguments);
        Assert.Contains("67108864", MediaProbe.ProbeArguments);

        Assert.DoesNotContain("-show_format", MediaProbe.ProbeArguments);
        Assert.DoesNotContain("-show_streams", MediaProbe.ProbeArguments);
        Assert.DoesNotContain("-show_chapters", MediaProbe.ProbeArguments);
    }

    [Theory]
    [InlineData("1A45DFA3874282847765626D", true)]  // WebM DocType
    [InlineData("1A45DFA340074282847765626D", true)] // Two-byte header length
    [InlineData("1A45DFA387428284776562", false)]     // Truncated
    [InlineData("1A45DFA387EC857765626D00", false)]   // "webm" inside Void
    [InlineData("1A45DFA3FF4282847765626D", false)]   // Unknown header length
    [InlineData("1A45DFA3874282FF7765626D", false)]   // Unknown field length
    [InlineData("1A45DFA3874282007765626D", false)]   // Invalid length marker
    public void WebmHeader_RequiresBoundedDocType(string hex, bool expected) =>
        Assert.Equal(expected, AudioContainerHeader.IsWebm(Convert.FromHexString(hex)));

    [Fact]
    public void Mp4Header_RequiresRecognizedMajorBrandAndCompleteBox()
    {
        Assert.True(AudioContainerHeader.IsMp4Audio("\0\0\0\u0010ftypisom0000"u8));
        Assert.False(AudioContainerHeader.IsMp4Audio("\0\0\0\u0014ftypqt  0000isom"u8));
        Assert.False(AudioContainerHeader.IsMp4Audio("\0\0\0\u0014ftypM4A 0000"u8));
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

    [FfmpegTheory]
    [InlineData("playlist.m3u8")]
    [InlineData("disguised.mp3")]
    public async Task InspectUploadAsync_RejectsHlsPlaylist(string fileName)
    {
        using var dir = new TestDirectory();
        var path = dir.WriteText(fileName, FfmpegTestHelpers.SampleHlsPlaylist);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));
    }

    [FfmpegTheory]
    [InlineData("concat.txt", "http://127.0.0.1:9999/secret.wav")]
    [InlineData("concat.mp3", "/etc/passwd")]
    public async Task InspectUploadAsync_RejectsFfconcat(string fileName, string target)
    {
        using var dir = new TestDirectory();
        var path = dir.WriteText(fileName, FfmpegTestHelpers.BuildFfconcatPayload(target));

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_RejectsPlainTextFileNamedMp3()
    {
        using var dir = new TestDirectory();
        var path = dir.WriteText("song.mp3", "not actually an audio file");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_RejectsVideoOnlyMp4()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp4Path = await FfmpegTestHelpers.CreateVideoOnlyMp4Async(dir.GetFilePath("video-only.mp4"), ct);

        await Assert.ThrowsAsync<UserFacingException>(() => MediaProbe.InspectUploadAsync(mp4Path, ct));
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_IdentifiesValidMp3AsKeepAsMp3()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "valid.mp3", seconds: 0.5, ct);
        var stagedPath = dir.GetFilePath("valid.upload");
        File.Move(mp3Path, stagedPath);

        var result = await MediaProbe.InspectUploadAsync(stagedPath, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_IdentifiesValidPcmWavAsKeepAsWav()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var wavPath = AudioTestFiles.WriteWave(dir.RootPath, "valid.upload", seconds: 0.5);

        var result = await MediaProbe.InspectUploadAsync(wavPath, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsWav, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_IdentifiesAlawAndFloat64WavAsTranscodeToMp3()
    {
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

    [FfmpegFact]
    public async Task InspectUploadAsync_IdentifiesMislabelledFlacAsNativeFlac()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var flacAsMp3Path = await FfmpegTestHelpers.CreateFlacFromWaveAsync(
            dir.RootPath,
            "mislabelled.mp3",
            seconds: 0.5,
            ct);

        var result = await MediaProbe.InspectUploadAsync(flacAsMp3Path, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsFlac, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [FfmpegFact]
    public async Task VerifyMp3DurationAsync_AndStreamingDecode_RejectForgedXingDuration()
    {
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
            using var reader = await AudioInput.OpenAsync(forgedPath, cancellationToken: ct);
            var buf = new float[4096];
            while (reader.Read(buf) > 0)
            {
            }
        });
    }

    [FfmpegTheory]
    [InlineData("png")]
    [InlineData("mjpeg")]
    public async Task InspectUploadAsync_Mp3WithCoverArt_KeepsAsMp3(string imageCodec)
    {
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

    [FfmpegFact]
    public async Task InspectUploadAsync_OversizedCoverArt_KeepsAudioMetadata()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var coverPath = dir.GetFilePath("oversized.png");
        await File.WriteAllBytesAsync(coverPath, FfmpegTestHelpers.CreateZeroPng(5000, 5000), ct);

        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtFileAsync(
            dir.RootPath,
            "oversized-cover.mp3",
            audioCodec: "libmp3lame",
            coverPath,
            forceFormat: null,
            ct);

        var result = await MediaProbe.InspectUploadAsync(mp3Path, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_TooManyCovers_IsRejected()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3WithPicturesAsync(dir.RootPath, count: 8, ct);

        await Assert.ThrowsAsync<UserFacingException>(() => MediaProbe.InspectUploadAsync(mp3Path, ct));
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_SevenCovers_KeepsAudio()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateMp3WithPicturesAsync(dir.RootPath, count: 7, ct);

        var result = await MediaProbe.InspectUploadAsync(mp3Path, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.True(result.MediaInfo.Duration > TimeSpan.Zero);
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_HugeTextTag_KeepsAsMp3()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var baseMp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "base.mp3", seconds: 1.0, ct);
        var taggedMp3Path = dir.GetFilePath("huge-tag.mp3");
        await WriteMp3WithTxxxTagAsync(baseMp3Path, taggedMp3Path, payloadBytes: 5 * 1024 * 1024, ct);

        var result = await MediaProbe.InspectUploadAsync(taggedMp3Path, ct);

        Assert.Equal(MediaUploadDisposition.KeepAsMp3, result.Disposition);
        Assert.InRange(result.MediaInfo.Duration.TotalSeconds, 0.85, 1.15);
    }

    [FfmpegTheory]
    [InlineData("mp3")]
    [InlineData("m4a")]
    [InlineData("flac")]
    [InlineData("ogg")]
    [InlineData("mkv")]
    [InlineData("wav")]
    public async Task AnalyseAsync_ReadsDurationAcrossContainers(string container)
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var path = await FfmpegTestHelpers.CreateContainerAudioAsync(dir.RootPath, container, seconds: 1.0, ct);

        var probe = await MediaProbe.AnalyseAsync(path, ct);

        Assert.False(string.IsNullOrWhiteSpace(probe.FormatName));
        Assert.False(string.IsNullOrWhiteSpace(probe.AudioCodecName));
        Assert.InRange(probe.Info.Duration.TotalSeconds, 0.8, 1.25);
        Assert.True(probe.Info.SampleRateHz > 0);
        Assert.True(probe.Info.Channels > 0);
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_FlacWithCoverArt_KeepsOriginal()
    {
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

        Assert.Equal(MediaUploadDisposition.KeepAsFlac, result.Disposition);
        Assert.InRange(result.MediaInfo.Duration.TotalSeconds, 0.85, 1.15);
    }

    [FfmpegFact]
    public async Task InspectUploadAsync_M4aWithCoverArt_KeepsOriginal()
    {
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

        Assert.Equal(MediaUploadDisposition.KeepAsM4a, result.Disposition);
        Assert.InRange(result.MediaInfo.Duration.TotalSeconds, 0.85, 1.15);
    }

    [FfmpegFact]
    public async Task ProbeAsync_Mp3WithCoverArt_ReturnsInfo()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            dir.RootPath,
            "probe-cover.mp3",
            audioCodec: "libmp3lame",
            imageCodec: "png",
            forceFormat: null,
            ct);

        var info = await MediaProbe.ProbeAsync(mp3Path, NullLogger.Instance, ct);

        Assert.NotNull(info);
        Assert.InRange(info.Value.Duration.TotalSeconds, 0.85, 1.15);
        Assert.True(info.Value.SampleRateHz > 0);
        Assert.True(info.Value.Channels > 0);
    }

    [FfmpegFact]
    public async Task VerifyMp3DurationAsync_Mp3WithCoverArt_Passes()
    {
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

        using var reader = await AudioInput.OpenAsync(mp3Path, cancellationToken: ct);
        var buffer = new float[4096];
        var totalRead = 0;
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            totalRead += read;
        }

        Assert.True(totalRead > 0);
    }

    [Fact]
    public async Task RunGatedAsync_GateFull_ThrowsServerBusyAfterQueueTimeout()
    {
        using var gate = new SemaphoreSlim(0, 1);
        var bodyCalled = false;

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.RunGatedAsync(
                gate,
                TimeSpan.FromMilliseconds(50),
                _ =>
                {
                    bodyCalled = true;
                    return Task.FromResult(1);
                },
                TestContext.Current.CancellationToken));

        Assert.Equal(503, ex.StatusCode);
        Assert.False(bodyCalled);
    }

    [Fact]
    public async Task RunGatedAsync_BodyThrows_ReleasesPermit()
    {
        using var gate = new SemaphoreSlim(1, 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MediaProbe.RunGatedAsync<int>(
                gate,
                TimeSpan.FromSeconds(1),
                _ => throw new InvalidOperationException("boom"),
                TestContext.Current.CancellationToken));

        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task RunGatedAsync_CallerCancelledWhileWaiting_ThrowsOperationCanceled()
    {
        using var gate = new SemaphoreSlim(0, 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaProbe.RunGatedAsync(
                gate,
                TimeSpan.FromSeconds(10),
                _ => Task.FromResult(1),
                cts.Token));
    }

    [FfmpegTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UploadProbe_BlockedInput_KillsProcess(bool verifyDuration, bool abort)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "FIFO blocking test requires Linux.");

        using var ws = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 1));
        using var staging = ws.UserWorkspace.OpenStaging(1);
        var fifoPath = staging.GetPath(AudioService.StagedUploadName);
        var ct = TestContext.Current.CancellationToken;

        using (var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", fifoPath)
        {
            RedirectStandardError = true,
            UseShellExecute = false
        }))
        {
            Assert.NotNull(mkfifo);
            await mkfifo!.WaitForExitAsync(ct);
            Assert.Equal(0, mkfifo.ExitCode);
        }

        try
        {
            using var guardCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            guardCts.CancelAfter(TimeSpan.FromSeconds(10));
            if (verifyDuration)
            {
                var scan = ws.AudioService.StoreNativeUploadAsync(
                    staging, new AudioFile { Extension = ".mp3" },
                    new AudioMediaInfo(TimeSpan.FromSeconds(1), 44100, 2), guardCts.Token);
                while (FindProcessesReferencingPath(fifoPath).Count == 0)
                {
                    await Task.Delay(20, guardCts.Token);
                }
                if (abort)
                {
                    await guardCts.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
                }
                else
                {
                    ws.Clock.Advance(ws.UserWorkspace.Limits.ProcessingTimeout);
                    var error = await Assert.ThrowsAsync<UserFacingException>(() => scan);
                    Assert.Equal(504, error.StatusCode);
                }

                Assert.False(Directory.Exists(staging.DirectoryPath));
                Assert.Equal(0, ws.UserWorkspace.ReservedBytes);
            }
            else
            {
                var probeTask = MediaProbe.AnalyseAsync(fifoPath, TimeSpan.FromMilliseconds(500), ct);
                var timeoutEx = await Assert.ThrowsAsync<TimeoutException>(() => probeTask.WaitAsync(guardCts.Token));
                Assert.Contains("ffprobe", timeoutEx.Message, StringComparison.Ordinal);
            }

            var deadline = DateTime.UtcNow.AddSeconds(2);
            List<int> survivors;
            while (true)
            {
                survivors = FindProcessesReferencingPath(fifoPath);
                if (survivors.Count == 0 || DateTime.UtcNow >= deadline)
                {
                    break;
                }

                await Task.Delay(50, ct);
            }

            Assert.Empty(survivors);
        }
        finally
        {
            foreach (var pid in FindProcessesReferencingPath(fifoPath))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best-effort cleanup of any surviving probe or scan.
                }
            }
        }
    }

    private static List<int> FindProcessesReferencingPath(string path)
    {
        var result = new List<int>();
        var selfPid = Environment.ProcessId;

        foreach (var procDir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(procDir), out var pid) || pid == selfPid)
            {
                continue;
            }

            try
            {
                var cmdline = File.ReadAllText(Path.Combine(procDir, "cmdline"));
                if (cmdline.Contains(path, StringComparison.Ordinal))
                {
                    result.Add(pid);
                }
            }
            catch
            {
                // Process exited or /proc entry is not readable.
            }
        }

        return result;
    }

    private static async Task WriteMp3WithTxxxTagAsync(
        string sourceMp3Path,
        string targetMp3Path,
        int payloadBytes,
        CancellationToken cancellationToken)
    {
        var mp3Bytes = await File.ReadAllBytesAsync(sourceMp3Path, cancellationToken);
        var audioOffset = 0;
        if (mp3Bytes.Length >= 10
            && mp3Bytes[0] == (byte)'I'
            && mp3Bytes[1] == (byte)'D'
            && mp3Bytes[2] == (byte)'3')
        {
            var existingSize = ((mp3Bytes[6] & 0x7F) << 21)
                | ((mp3Bytes[7] & 0x7F) << 14)
                | ((mp3Bytes[8] & 0x7F) << 7)
                | (mp3Bytes[9] & 0x7F);
            audioOffset = Math.Min(mp3Bytes.Length, 10 + existingSize);
        }

        var description = Encoding.ASCII.GetBytes("pad\0");
        var frameBodySize = 1 + description.Length + payloadBytes;
        var tagSize = 10 + frameBodySize;

        await using var stream = File.Create(targetMp3Path);
        Span<byte> header = stackalloc byte[10];
        header[0] = (byte)'I';
        header[1] = (byte)'D';
        header[2] = (byte)'3';
        header[3] = 3; // ID3v2.3
        header[4] = 0;
        header[5] = 0;
        header[6] = (byte)((tagSize >> 21) & 0x7F);
        header[7] = (byte)((tagSize >> 14) & 0x7F);
        header[8] = (byte)((tagSize >> 7) & 0x7F);
        header[9] = (byte)(tagSize & 0x7F);
        stream.Write(header);

        Span<byte> frameHeader = stackalloc byte[10];
        "TXXX"u8.CopyTo(frameHeader);
        BinaryPrimitives.WriteInt32BigEndian(frameHeader.Slice(4, 4), frameBodySize);
        frameHeader[8] = 0;
        frameHeader[9] = 0;
        stream.Write(frameHeader);

        stream.WriteByte(0); // ISO-8859-1 encoding
        stream.Write(description);

        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)'A');
        var remaining = payloadBytes;
        while (remaining > 0)
        {
            var toWrite = Math.Min(chunk.Length, remaining);
            await stream.WriteAsync(chunk.AsMemory(0, toWrite), cancellationToken);
            remaining -= toWrite;
        }

        await stream.WriteAsync(mp3Bytes.AsMemory(audioOffset), cancellationToken);
    }
}

public class MediaProbeDiagnosticTests
{
    [FfmpegFact]
    public async Task InspectUpload_Corrupt_ThrowsUnreadableWithCause()
    {
        using var dir = new TestDirectory();
        var path = dir.WriteText("private-recording.upload", "corrupt file");

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            MediaProbe.InspectUploadAsync(path, TestContext.Current.CancellationToken));

        Assert.NotNull(ex.InnerException);
        Assert.Matches(@"ffprobe exited with code \d+ \(stderr: len=\d+,sha256=[0-9a-f]{8}\)$", ex.InnerException.Message);
        Assert.DoesNotContain(dir.RootPath, ex.InnerException.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-recording.upload", ex.InnerException.Message, StringComparison.Ordinal);
    }
}
