using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class AudioUploadServiceTests
{
    private static async Task<AudioFile> SaveAsync(
        AudioUploadService uploads,
        IUserWorkspace workspace,
        IBrowserFile file,
        CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream(maxAllowedSize: Math.Max(file.Size, 1));
        return await uploads.SaveUploadAsync(workspace, file.Name, file.Size, stream, cancellationToken);
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsFilesLargerThanUploadLimitWithoutCreatingWorkspaceDirectory()
    {
        using var workspaces = new TestWorkspaceManager(limits: TestOptions.AudioLimits(o => o.MaxUploadMegabytes = 0.001));
        var workspace = workspaces.CreateGuestWorkspace(out _);
        var uploads = new AudioUploadService();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, workspace, FakeBrowserFile.FromBytes("big.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(workspace.RootPath));
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsSpoofedDeclaredSizeWhenStreamExceedsLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxUploadMegabytes = 0.002));
        var uploads = new AudioUploadService();
        await using var stream = new MemoryStream(new byte[8192]);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            uploads.SaveUploadAsync(testWs.UserWorkspace, "spoof.mp3", declaredSizeBytes: 128, stream, TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsQuotaExceededUploadWithoutCreatingWorkspaceDirectory()
    {
        using var workspaces = new TestWorkspaceManager(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.001));
        var workspace = workspaces.CreateGuestWorkspace(out _);
        var uploads = new AudioUploadService();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, workspace, FakeBrowserFile.FromBytes("over-quota.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(workspace.RootPath));
    }

    [Fact]
    public async Task SaveUploadAsync_RejectsFilesOverRemainingQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.01));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 8 * 1024);
        var uploads = new AudioUploadService();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromBytes("song.mp3", 4 * 1024), TestContext.Current.CancellationToken));

        Assert.Single(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_RejectsAndDeletesTracksLongerThanLimit()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01));
        var uploads = new AudioUploadService();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromWave("long.wav", seconds: 1.5), TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_AcceptsFileWithinLimitsAndRecordsDuration()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var stored = await SaveAsync(
            uploads,
            testWs.UserWorkspace,
            FakeBrowserFile.FromWave("short.wav", seconds: 1.5),
            TestContext.Current.CancellationToken);

        Assert.True(File.Exists(stored.FullPath));
        Assert.InRange(stored.Duration.TotalSeconds, 1.4, 1.6);
        Assert.True(stored.SampleRateHz > 0);
        Assert.True(stored.Channels > 0);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_RejectsUnreadableAudioAndDeletesFile()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromBytes("corrupt.wav", 128, "audio/wav"), TestContext.Current.CancellationToken));

        Assert.Equal(UserFacingException.UnreadableAudio().Message, ex.Message);
        Assert.Empty(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_NonMp3Wav_RejectsTooLongTrackBeforeQueueingConversion()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var testWs = new TestWorkspace(
                limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01),
                jobScheduler: scheduler);
            var uploads = new AudioUploadService();

            var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
                SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromAiff("long.aiff", seconds: 1.5), ct));

            Assert.Contains("min", ex.Message, StringComparison.Ordinal);
            Assert.Empty(testWs.Files);
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_RejectsM3u8PlaylistAndLeavesNoFiles()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var playlist = FakeBrowserFile.FromText(
            "evil.m3u8",
            FfmpegTestHelpers.SampleHlsPlaylist,
            "application/vnd.apple.mpegurl");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, playlist, TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_RejectsFfconcatAndLeavesNoFiles()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var ffconcat = FakeBrowserFile.FromText(
            "evil.mp3",
            FfmpegTestHelpers.BuildFfconcatPayload("http://127.0.0.1:9999/secret.wav"),
            "audio/mpeg");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, ffconcat, TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_RejectsTextFileNamedMp3AndLeavesNoFiles()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var fakeMp3 = FakeBrowserFile.FromText("song.mp3", "hello world, not audio", "audio/mpeg");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, fakeMp3, TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_RejectsVideoOnlyMp4WithoutQueueingAndLeavesNoFiles()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp4Path = await FfmpegTestHelpers.CreateVideoOnlyMp4Async(tempDir.GetFilePath("video-only.mp4"), ct);
        var mp4Bytes = await File.ReadAllBytesAsync(mp4Path, ct);

        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var testWs = new TestWorkspace(jobScheduler: scheduler);
            var uploads = new AudioUploadService();

            await Assert.ThrowsAsync<UserFacingException>(() =>
                SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromBytes("video.mp4", mp4Bytes, "video/mp4"), ct));

            Assert.Empty(testWs.Files);
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_MislabelledFlacAsMp3_TranscodesCleanlyToValidMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var flacPath = await FfmpegTestHelpers.CreateFlacFromWaveAsync(tempDir.RootPath, "source.flac", seconds: 0.8, ct);
        var flacBytes = await File.ReadAllBytesAsync(flacPath, ct);

        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var stored = await SaveAsync(
            uploads,
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("track.mp3", flacBytes, "audio/mpeg"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.True(File.Exists(stored.FullPath));
        Assert.Single(testWs.Files);
        Assert.InRange(stored.Duration.TotalSeconds, 0.7, 0.95);

        var inspection = await MediaProbe.InspectUploadAsync(stored.FullPath, ct);
        Assert.Equal(MediaUploadDisposition.KeepAsMp3, inspection.Disposition);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_ValidMp3_KeepsDirectlyWithoutReencoding()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(tempDir.RootPath, "source.mp3", seconds: 0.8, ct);
        var mp3Bytes = await File.ReadAllBytesAsync(mp3Path, ct);

        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var stored = await SaveAsync(
            uploads,
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("track.mp3", mp3Bytes, "audio/mpeg"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.Equal(mp3Bytes.Length, stored.SizeBytes);
        Assert.Equal(mp3Bytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_ForgedXingHeaderMp3_RejectsDurationSpoofingAndLeavesNoFiles()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(tempDir.RootPath, "real4s.mp3", seconds: 4.0, ct);
        var forgedBytes = await File.ReadAllBytesAsync(mp3Path, ct);
        Assert.True(FfmpegTestHelpers.TryForgeXingFrameCount(forgedBytes, claimedFrames: 38)); // ~1.0s claimed for 4.0s audio

        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromBytes("forged.mp3", forgedBytes, "audio/mpeg"), ct));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_AlawWav_TranscodesToMp3InsteadOfKeepingWav()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var alawPath = await FfmpegTestHelpers.CreateEncodedWavFromWaveAsync(
            tempDir.RootPath,
            "alaw.wav",
            audioCodec: "pcm_alaw",
            seconds: 0.8,
            ct);
        var alawBytes = await File.ReadAllBytesAsync(alawPath, ct);

        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var stored = await SaveAsync(
            uploads,
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("alaw.wav", alawBytes, "audio/wav"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.True(File.Exists(stored.FullPath));
        Assert.Single(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_Mp3WithCoverArt_KeepsDirectlyWithoutReencoding()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp3Path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            tempDir.RootPath,
            "cover.mp3",
            audioCodec: "libmp3lame",
            imageCodec: "mjpeg",
            forceFormat: null,
            ct);
        var mp3Bytes = await File.ReadAllBytesAsync(mp3Path, ct);

        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var stored = await SaveAsync(
            uploads,
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("cover.mp3", mp3Bytes, "audio/mpeg"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.Equal(mp3Bytes.Length, stored.SizeBytes);
        Assert.Equal(mp3Bytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_FlacWithCoverArt_TranscodesToMp3()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var flacPath = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(
            tempDir.RootPath,
            "cover.flac",
            audioCodec: "flac",
            imageCodec: "png",
            forceFormat: null,
            ct);
        var flacBytes = await File.ReadAllBytesAsync(flacPath, ct);

        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService();

        var stored = await SaveAsync(
            uploads,
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("cover.flac", flacBytes, "audio/flac"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.True(File.Exists(stored.FullPath));
        Assert.InRange(stored.Duration.TotalSeconds, 0.85, 1.15);
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [Theory]
    [InlineData("mp3", "mjpeg", "libmp3lame")]
    [InlineData("mp3", "png", "libmp3lame")]
    [InlineData("flac", "png", "flac")]
    [InlineData("m4a", "mjpeg", "aac")]
    [InlineData("mp3", "gif", "libmp3lame")]
    [InlineData("mp3", "webp", "libmp3lame")]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_WithCoverArt_StoresJpegCover(string format, string image, string codec)
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var path = image is "gif" or "webp"
            ? await FfmpegTestHelpers.CreateMp3WithPictureAsync(dir.RootPath, image, ct)
            : await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(dir.RootPath, "track." + format, codec, image, null, ct);
        using var ws = new TestWorkspace();
        await using var stream = File.OpenRead(path);
        var file = await new AudioUploadService().SaveUploadAsync(ws.UserWorkspace, Path.GetFileName(path), stream.Length, stream, ct);
        Assert.NotNull(file.Cover);
        Assert.InRange(file.Cover.Jpeg.Length, 3, 65536);
        Assert.True(file.Cover.Jpeg.Span.StartsWith(new byte[] { 255, 216, 255 }));
        Assert.Single(ws.Files);
        if (format != "mp3")
        {
            await FfmpegTestHelpers.AssertHasAttachedPictureStreamAsync(file.FullPath, ct, thumbnail: true);
        }
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("svg")]
    [InlineData("budget")]
    [RequiresFfmpeg]
    public async Task SaveUploadAsync_UnusableCover_StillStoresAudio(string reason)
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        if (reason == "budget")
        {
            ws.AudioService.AddTrack(new AudioFile { FileNameWithoutExtension = "full", Cover = new CoverArt(new byte[CoverArt.WorkspaceBudget]) });
        }
        var image = reason switch
        {
            "oversized" => FfmpegTestHelpers.CreateZeroPng(5000, 5000),
            "svg" => "<svg/>"u8.ToArray(),
            _ => FfmpegTestHelpers.CreateZeroPng(20, 20)
        };
        var path = await FfmpegTestHelpers.CreateMp3WithPictureAsync(dir.RootPath, "png", ct, image);
        await using var stream = File.OpenRead(path);
        var file = await new AudioUploadService().SaveUploadAsync(ws.UserWorkspace, "song.mp3", stream.Length, stream, ct);
        Assert.Null(file.Cover);
        Assert.Single(ws.Files);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task Transcode_WhenOnlyAudioFits_KeepsTrackWithoutEmbeddingThumbnail()
    {
        FfmpegTestHelpers.SkipIfMissing();
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(dir.RootPath, "track.m4a", "aac", "mjpeg", null, ct);
        using var ws = new TestWorkspace(limits: new() { GuestQuotaMegabytes = 0.026, UserQuotaMegabytes = 0.026 });
        await using var stream = File.OpenRead(path);
        var stored = await new AudioUploadService().SaveUploadAsync(ws.UserWorkspace, "track.m4a", stream.Length, stream, ct);
        Assert.NotNull(stored.Cover);
        var probe = await MediaProbe.AnalyseAsync(stored.FullPath, ct);
        Assert.Null(probe.CoverStreamIndex);
        Assert.True(stored.SizeBytes <= ws.UserWorkspace.QuotaBytes);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task Mp3Output_WithCover_EmbedsPictureAndReuploads()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        var path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(dir.RootPath, "in.mp3", "libmp3lame", "png", null, ct);
        var uploads = new AudioUploadService();
        await using var input = File.OpenRead(path);
        var source = await uploads.SaveUploadAsync(ws.UserWorkspace, "in.mp3", input.Length, input, ct);
        Assert.NotNull(source.Cover);
        var service = ws.AudioService;
        var wav = await service.ApplyEffectsAsync(source.Id, AudioEffectsSettings.Create(outputFormat: AudioOutputFormat.Wav), ct);
        Assert.Same(source.Cover, wav.Cover);
        var outputs = new[]
        {
            await service.ConvertToMp3Async(wav.Id, ct),
            await service.ApplyEffectsAsync(source.Id, AudioEffectsSettings.Default, ct),
            await service.CutAsync(source.Id, AudioCutSettings.Create(0, 0.75), ct)
        };
        foreach (var output in outputs)
        {
            Assert.Same(source.Cover, output.Cover);
            await FfmpegTestHelpers.AssertHasAttachedPictureStreamAsync(output.FullPath, ct, thumbnail: true);
            await using var encoded = File.OpenRead(output.FullPath);
            var reuploaded = await uploads.SaveUploadAsync(ws.UserWorkspace, "again.mp3", encoded.Length, encoded, ct);
            Assert.NotNull(reuploaded.Cover);
            Assert.InRange(Math.Abs((output.Duration - reuploaded.Duration).TotalSeconds), 0, 0.1);
        }
    }

    [Fact]
    public async Task SaveUploadAsync_SealedWorkspace_ThrowsWorkspaceMoving()
    {
        using var testWs = new TestWorkspace();
        testWs.UserWorkspace.SealForAdoption();
        var uploads = new AudioUploadService();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(uploads, testWs.UserWorkspace, FakeBrowserFile.FromBytes("song.mp3", 1024), TestContext.Current.CancellationToken));

        Assert.Equal(UserFacingException.WorkspaceMoving().Message, ex.Message);
        Assert.Empty(testWs.Files);
    }
}
