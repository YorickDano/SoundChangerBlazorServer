using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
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
        Assert.Contains("-max_pixels 16777216", MediaProbe.ProbeArgs, StringComparison.Ordinal);

        Assert.DoesNotContain("mjpeg", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("png", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bmp", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-max_pixels", MediaProbe.SafeInputArgs, StringComparison.OrdinalIgnoreCase);

        Assert.All(MediaProbe.SafeInputArguments, arg =>
        {
            Assert.DoesNotContain("mjpeg", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("png", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bmp", arg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("-max_pixels", arg, StringComparison.OrdinalIgnoreCase);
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
    public async Task InspectUploadAsync_OversizedCoverArt_KeepsAudioMetadata()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var coverPath = dir.GetFilePath("oversized.png");
        await File.WriteAllBytesAsync(coverPath, CreateZeroPng(5000, 5000), ct);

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

        var analysis = await MediaProbe.AnalyseAsync(mp3Path, ct);
        Assert.True(analysis.PrimaryVideoStream is null || analysis.PrimaryVideoStream.Width == 0);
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

        Assert.True(ex.IsServerBusy);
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

    [Fact]
    [RequiresFfmpeg]
    public async Task AnalyseAsync_BlockedInput_TimesOutAndKillsFfprobe()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "FIFO blocking test requires Linux.");
        FfmpegTestHelpers.SkipIfMissing();

        using var dir = new TestDirectory();
        var fifoPath = dir.GetFilePath("blocked.mp3");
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
            guardCts.CancelAfter(TimeSpan.FromSeconds(5));
            var probeTask = MediaProbe.AnalyseAsync(fifoPath, TimeSpan.FromMilliseconds(500), ct);
            var timeoutEx = await Assert.ThrowsAsync<TimeoutException>(() => probeTask.WaitAsync(guardCts.Token));
            Assert.Contains("ffprobe", timeoutEx.Message, StringComparison.Ordinal);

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
                    // Best-effort cleanup of any surviving ffprobe process.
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

    private static byte[] CreateZeroPng(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // 8-bit grayscale
        WritePngChunk(ms, "IHDR"u8, ihdr);

        using (var idat = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                var scanline = new byte[width + 1];
                for (var y = 0; y < height; y++)
                {
                    zlib.Write(scanline);
                }
            }

            WritePngChunk(ms, "IDAT"u8, idat.ToArray());
        }

        WritePngChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        stream.Write(buf);
        stream.Write(type);
        stream.Write(data);

        var crc = 0xFFFF_FFFFu;
        foreach (var b in type)
        {
            crc = UpdateCrc32(crc, b);
        }

        foreach (var b in data)
        {
            crc = UpdateCrc32(crc, b);
        }

        BinaryPrimitives.WriteUInt32BigEndian(buf, crc ^ 0xFFFF_FFFFu);
        stream.Write(buf);

        static uint UpdateCrc32(uint c, byte b)
        {
            c ^= b;
            for (var i = 0; i < 8; i++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB8_8320u : c >> 1;
            }

            return c;
        }
    }
}
