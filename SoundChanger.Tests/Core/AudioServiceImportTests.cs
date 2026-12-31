using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging.Abstractions;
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

namespace SoundChanger.Tests.Core;

public class AudioServiceImportTests
{
    private static async Task<AudioFile> SaveAsync(
        IUserWorkspace workspace,
        IBrowserFile file,
        CancellationToken cancellationToken,
        Guid? uploadId = null)
    {
        await using var stream = file.OpenReadStream(maxAllowedSize: Math.Max(file.Size, 1));
        return await workspace.AudioService.ImportUploadAsync(file.Name, file.Size, stream, cancellationToken, uploadId);
    }

    private static void AssertNoFilesOrStaging(TestWorkspace ws)
    {
        Assert.Empty(ws.Files);
        var stagingDir = Path.Combine(ws.RootPath, UserWorkspace.StagingFolderName);
        if (Directory.Exists(stagingDir))
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingDir));
        }
    }

    [Fact]
    public async Task ImportUploadAsync_RejectsFilesLargerThanUploadLimitWithoutCreatingWorkspaceDirectory()
    {
        using var workspaces = new TestWorkspaceManager(limits: TestOptions.AudioLimits(o => o.MaxUploadMegabytes = 0.001));
        var workspace = workspaces.CreateGuestWorkspace(out _);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(workspace, FakeBrowserFile.FromBytes("big.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(workspace.RootPath));
    }

    [Fact]
    public async Task ImportUploadAsync_RejectsSpoofedDeclaredSizeWhenStreamExceedsLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxUploadMegabytes = 0.002));
        await using var stream = new MemoryStream(new byte[8192]);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.AudioService.ImportUploadAsync("spoof.mp3", declaredSizeBytes: 128, stream, TestContext.Current.CancellationToken));

        AssertNoFilesOrStaging(testWs);
    }

    [Fact]
    public async Task ImportUploadAsync_RejectsQuotaExceededUploadWithoutCreatingWorkspaceDirectory()
    {
        using var workspaces = new TestWorkspaceManager(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.001));
        var workspace = workspaces.CreateGuestWorkspace(out _);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(workspace, FakeBrowserFile.FromBytes("over-quota.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(workspace.RootPath));
    }

    [Fact]
    public async Task ImportUploadAsync_RejectsFilesOverRemainingQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.01));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 8 * 1024);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromBytes("song.mp3", 4 * 1024), TestContext.Current.CancellationToken));

        Assert.Single(testWs.Files);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_RejectsAndDeletesTracksLongerThanLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01));

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromWave("long.wav", seconds: 1.5), TestContext.Current.CancellationToken));

        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_AcceptsFileWithinLimitsAndRecordsDuration()
    {
        using var testWs = new TestWorkspace();

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromWave("short.wav", seconds: 1.5),
            TestContext.Current.CancellationToken);

        Assert.True(File.Exists(stored.FullPath));
        Assert.InRange(stored.Duration.TotalSeconds, 1.4, 1.6);
        Assert.True(stored.SampleRateHz > 0);
        Assert.True(stored.Channels > 0);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_RejectsUnreadableAudioAndDeletesFile()
    {
        using var testWs = new TestWorkspace();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromBytes("corrupt.wav", 128, "audio/wav"), TestContext.Current.CancellationToken));

        Assert.Equal(UserFacingException.UnreadableAudio().Message, ex.Message);
        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_NonMp3Wav_RejectsTooLongTrackBeforeQueueingConversion()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        }, NullLogger<AudioJobScheduler>.Instance);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var testWs = new TestWorkspace(
                limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01),
                jobScheduler: scheduler);

            var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
                SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromAiff("long.aiff", seconds: 1.5), ct));

            Assert.Contains("min", ex.Message, StringComparison.Ordinal);
            AssertNoFilesOrStaging(testWs);
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_RejectsM3u8PlaylistAndLeavesNoFiles()
    {
        using var testWs = new TestWorkspace();

        var playlist = FakeBrowserFile.FromText(
            "evil.m3u8",
            FfmpegTestHelpers.SampleHlsPlaylist,
            "application/vnd.apple.mpegurl");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, playlist, TestContext.Current.CancellationToken));

        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_RejectsFfconcatAndLeavesNoFiles()
    {
        using var testWs = new TestWorkspace();

        var ffconcat = FakeBrowserFile.FromText(
            "evil.mp3",
            FfmpegTestHelpers.BuildFfconcatPayload("http://127.0.0.1:9999/secret.wav"),
            "audio/mpeg");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, ffconcat, TestContext.Current.CancellationToken));

        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_RejectsTextFileNamedMp3AndLeavesNoFiles()
    {
        using var testWs = new TestWorkspace();

        var fakeMp3 = FakeBrowserFile.FromText("song.mp3", "hello world, not audio", "audio/mpeg");

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, fakeMp3, TestContext.Current.CancellationToken));

        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_RejectsVideoOnlyMp4WithoutQueueingAndLeavesNoFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp4Path = await FfmpegTestHelpers.CreateVideoOnlyMp4Async(tempDir.GetFilePath("video-only.mp4"), ct);
        var mp4Bytes = await File.ReadAllBytesAsync(mp4Path, ct);

        var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        }, NullLogger<AudioJobScheduler>.Instance);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var testWs = new TestWorkspace(jobScheduler: scheduler);

            await Assert.ThrowsAsync<UserFacingException>(() =>
                SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromBytes("video.mp4", mp4Bytes, "video/mp4"), ct));

            AssertNoFilesOrStaging(testWs);
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }

    [FfmpegTheory]
    [InlineData("mkv", "webm")]
    [InlineData("mov", "m4a")]
    public async Task ImportUploadAsync_AmbiguousDemuxer_UsesPlaybackCopyForNonBrowserContainer(
        string container, string misleadingExtension)
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        var path = await FfmpegTestHelpers.CreateContainerAudioAsync(dir.RootPath, container, 1, ct);
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var stored = await SaveAsync(ws.UserWorkspace,
            FakeBrowserFile.FromBytes("track." + misleadingExtension, bytes), ct);
        Assert.Equal(".mp3", stored.Extension);
        Assert.NotNull(stored.RetainedSourcePath);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stored.RetainedSourcePath, ct));
        Assert.Equal("mp3", (await MediaProbe.AnalyseAsync(stored.FullPath, ct)).AudioCodecName);
    }

    [FfmpegTheory]
    [InlineData("ogg")]
    [InlineData("webm")]
    public async Task ImportUploadAsync_VorbisOrOpus_PreservesContainerAndAudio(string format)
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        var path = await FfmpegTestHelpers.CreateContainerAudioAsync(dir.RootPath, format, 1, ct);
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var stored = await SaveAsync(ws.UserWorkspace,
            FakeBrowserFile.FromBytes("audio.bin", bytes), ct);
        Assert.Equal("." + format, stored.Extension);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
        Assert.Single(ws.Files);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_MislabelledFlacAsMp3_KeepsOriginal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var flacPath = await FfmpegTestHelpers.CreateFlacFromWaveAsync(tempDir.RootPath, "source.flac", seconds: 0.8, ct);
        var flacBytes = await File.ReadAllBytesAsync(flacPath, ct);

        using var testWs = new TestWorkspace();

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("track.mp3", flacBytes, "audio/mpeg"),
            ct);

        Assert.Equal(".flac", stored.Extension);
        Assert.Equal(flacBytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
        Assert.True(File.Exists(stored.FullPath));
        Assert.Single(testWs.Files);
        Assert.InRange(stored.Duration.TotalSeconds, 0.7, 0.95);

        var inspection = await MediaProbe.InspectUploadAsync(stored.FullPath, ct);
        Assert.Equal(MediaUploadDisposition.KeepAsFlac, inspection.Disposition);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_ValidMp3_KeepsDirectlyWithoutReencoding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(tempDir.RootPath, "source.mp3", seconds: 0.8, ct);
        var mp3Bytes = await File.ReadAllBytesAsync(mp3Path, ct);

        using var testWs = new TestWorkspace();

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("track.mp3", mp3Bytes, "audio/mpeg"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.Equal(mp3Bytes.Length, stored.SizeBytes);
        Assert.Equal(mp3Bytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_NativeFormat_DoesNotWaitForBusyProcessingLane()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "track.mp3", 0.5, ct);
        var file = FakeBrowserFile.FromBytes("track.mp3", await File.ReadAllBytesAsync(path, ct));
        using var ws = new TestWorkspace();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var render = ws.UserWorkspace.RunJobAsync(AudioJobKind.Processing, _ => release.Task, ct);
        try
        {
            var id = Guid.NewGuid();
            var stored = await SaveAsync(ws.UserWorkspace, file, ct, id).WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(file.Size, stored.SizeBytes);
            Assert.Equal(AudioJobState.Running, ws.UserWorkspace.JobState);
            Assert.False(ws.UserWorkspace.IsUploadWaiting(id));
        }
        finally
        {
            release.TrySetResult(true);
            await render;
        }
    }

    public enum LaneOutcome { Release, Timeout, Cancel, GlobalQueueTimeout }

    [FfmpegTheory]
    [InlineData(LaneOutcome.Release)]
    [InlineData(LaneOutcome.Timeout)]
    [InlineData(LaneOutcome.Cancel)]
    [InlineData(LaneOutcome.GlobalQueueTimeout)]
    public async Task ImportUploadAsync_Transcode_WaitsForLaneAndCleansStaging(LaneOutcome outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var limits = TestOptions.AudioLimits(o => o.MaxConcurrentProcessingJobs = 1);
        var scheduler = new AudioJobScheduler(limits, NullLogger<AudioJobScheduler>.Instance);
        using var ws = new TestWorkspace(jobScheduler: scheduler);
        using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid();
        ws.UserWorkspace.Changed += () =>
        {
            if (ws.UserWorkspace.IsUploadWaiting(id))
            {
                waiting.TrySetResult();
            }
        };
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var global = outcome == LaneOutcome.GlobalQueueTimeout;
        var render = global
            ? scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => release.Task, cancellationToken: ct)
            : ws.UserWorkspace.RunJobAsync(AudioJobKind.Processing, _ => release.Task, ct);
        try
        {
            var upload = SaveAsync(ws.UserWorkspace, FakeBrowserFile.FromAiff("track.aiff", 0.5), uploadCts.Token, id);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(ws.UserWorkspace.IsUploadWaiting(id));
            Assert.False(ws.UserWorkspace.IsUploadWaiting(Guid.NewGuid()));
            ws.Clock.Advance(TimeSpan.FromSeconds(119));
            Assert.False(upload.IsCompleted);

            if (outcome == LaneOutcome.Release)
            {
                release.SetResult(true);
                var stored = await upload.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal(".mp3", stored.Extension);
                Assert.True(File.Exists(stored.RetainedSourcePath));
            }
            else
            {
                if (outcome is LaneOutcome.Timeout or LaneOutcome.GlobalQueueTimeout)
                {
                    ws.Clock.Advance(TimeSpan.FromSeconds(1));
                    var error = await Assert.ThrowsAsync<UserFacingException>(() => upload.WaitAsync(TimeSpan.FromSeconds(5), ct));
                    Assert.True(error.IsWorkspaceBusy);
                }
                else
                {
                    await uploadCts.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload.WaitAsync(TimeSpan.FromSeconds(5), ct));
                }

                AssertNoFilesOrStaging(ws);
                Assert.Equal(global ? AudioJobState.Idle : AudioJobState.Running, ws.UserWorkspace.JobState);
                Assert.False(render.IsCompleted);
            }

            Assert.False(ws.UserWorkspace.IsUploadWaiting(id));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(ws.RootPath, UserWorkspace.StagingFolderName)));
        }
        finally
        {
            release.TrySetResult(true);
            await render;
        }
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_ForgedXingHeaderMp3_RejectsDurationSpoofingAndLeavesNoFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var mp3Path = await FfmpegTestHelpers.CreateMp3FromWaveAsync(tempDir.RootPath, "real4s.mp3", seconds: 4.0, ct);
        var forgedBytes = await File.ReadAllBytesAsync(mp3Path, ct);
        Assert.True(FfmpegTestHelpers.TryForgeXingFrameCount(forgedBytes, claimedFrames: 38)); // ~1.0s claimed for 4.0s audio

        using var testWs = new TestWorkspace();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromBytes("forged.mp3", forgedBytes, "audio/mpeg"), ct));

        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task GuestAdoption_RenamesSourcePairAndPreservesEditHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var manager = new TestWorkspaceManager();
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = manager.CreateUserWorkspace("google:source-owner", out var userKey);
        manager.AddTextFile(user, "track.mp3", "existing");
        var data = AudioTestFiles.GetAiffBytes(1.0);
        var source = await SaveAsync(guest,
            FakeBrowserFile.FromBytes("track.aiff", data, "audio/aiff"), ct);
        var cut = await guest.AudioService.CutAsync(source.Id, TestAudioData.WavCut(0.1, 0.6), ct);

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        var migrated = Assert.Single(user.AudioService.GetTracks(AudioFileKind.Cut));
        var original = Assert.IsType<AudioFile>(user.AudioService.TryGetById(migrated.ParentId!.Value));
        Assert.NotEqual(source.FileName, original.FileName);
        Assert.Equal(cut.SourceId, original.SourceId);
        Assert.Equal(data, await File.ReadAllBytesAsync(original.RetainedSourcePath!, ct));
        var version = await user.AudioService.ApplyEffectsAsync(migrated.Id, TestAudioData.WavEffects(), ct);
        Assert.Equal(TimeSpan.FromSeconds(0.5), version.Duration);
        Assert.Equal(await File.ReadAllBytesAsync(migrated.FullPath, ct), await File.ReadAllBytesAsync(version.FullPath, ct));
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_AlawWav_RetainsNativeInputAlongsideBrowserCopy()
    {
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

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("alaw.wav", alawBytes, "audio/wav"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.True(File.Exists(stored.FullPath));
        Assert.Equal(2, testWs.Files.Length);
        Assert.NotNull(stored.RetainedSourcePath);
        Assert.Equal(alawBytes, await File.ReadAllBytesAsync(stored.RetainedSourcePath, ct));
        Assert.Equal(stored.SizeBytes + alawBytes.Length, testWs.UserWorkspace.UsedBytes);

        // The playback copy is never used as the render input.
        await File.WriteAllBytesAsync(stored.FullPath, [1, 2, 3], ct);
        var version = await testWs.AudioService.ApplyEffectsAsync(stored.Id, TestAudioData.WavEffects(), ct);
        Assert.Null(version.RetainedSourcePath);
        Assert.InRange(version.Duration.TotalSeconds, 0.79, 0.81);
        testWs.AudioService.DeleteTrack(version.Id);
        testWs.AudioService.DeleteTrack(stored.Id);
        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_Mp3WithCoverArt_KeepsDirectlyWithoutReencoding()
    {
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

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("cover.mp3", mp3Bytes, "audio/mpeg"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.Equal(mp3Bytes.Length, stored.SizeBytes);
        Assert.Equal(mp3Bytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_FlacWithCoverArt_KeepsOriginal()
    {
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

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("cover.flac", flacBytes, "audio/flac"),
            ct);

        Assert.Equal(".flac", stored.Extension);
        Assert.Equal(flacBytes, await File.ReadAllBytesAsync(stored.FullPath, ct));
        Assert.True(File.Exists(stored.FullPath));
        Assert.InRange(stored.Duration.TotalSeconds, 0.85, 1.15);
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [FfmpegTheory]
    [InlineData("mp3", "mjpeg", "libmp3lame")]
    [InlineData("mp3", "png", "libmp3lame")]
    [InlineData("flac", "png", "flac")]
    [InlineData("m4a", "mjpeg", "aac")]
    [InlineData("mp3", "gif", "libmp3lame")]
    [InlineData("mp3", "webp", "libmp3lame")]
    public async Task ImportUploadAsync_WithCoverArt_StoresJpegCover(string format, string image, string codec)
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        var path = image is "gif" or "webp"
            ? await FfmpegTestHelpers.CreateMp3WithPictureAsync(dir.RootPath, image, ct)
            : await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(dir.RootPath, "track." + format, codec, image, null, ct);
        using var ws = new TestWorkspace();
        await using var stream = File.OpenRead(path);
        var file = await ws.AudioService.ImportUploadAsync(Path.GetFileName(path), stream.Length, stream, ct);
        Assert.NotNull(file.Cover);
        Assert.InRange(file.Cover.Jpeg.Length, 3, 65536);
        Assert.True(file.Cover.Jpeg.Span.StartsWith(new byte[] { 255, 216, 255 }));
        Assert.Single(ws.Files);
        if (format != "mp3")
        {
            Assert.Equal(await File.ReadAllBytesAsync(path, ct), await File.ReadAllBytesAsync(file.FullPath, ct));
        }
    }

    [FfmpegTheory]
    [InlineData("oversized")]
    [InlineData("svg")]
    [InlineData("budget")]
    public async Task ImportUploadAsync_UnusableCover_StillStoresAudio(string reason)
    {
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
        var file = await ws.AudioService.ImportUploadAsync("song.mp3", stream.Length, stream, ct);
        Assert.Null(file.Cover);
        Assert.Single(ws.Files);
    }

    [FfmpegFact]
    public async Task NativeM4a_WithinQuota_PreservesEmbeddedPicture()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(dir.RootPath, "track.m4a", "aac", "mjpeg", null, ct);
        using var ws = new TestWorkspace(limits: new() { GuestQuotaMegabytes = 0.026, UserQuotaMegabytes = 0.026 });
        await using var stream = File.OpenRead(path);
        var stored = await ws.AudioService.ImportUploadAsync("track.m4a", stream.Length, stream, ct);
        Assert.NotNull(stored.Cover);
        var probe = await MediaProbe.AnalyseAsync(stored.FullPath, ct);
        Assert.NotNull(probe.CoverStreamIndex);
        Assert.Equal(".m4a", stored.Extension);
        Assert.True(stored.SizeBytes <= ws.UserWorkspace.QuotaBytes);
    }

    [FfmpegFact]
    public async Task Mp3Output_WithCover_EmbedsPictureAndReuploads()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        var path = await FfmpegTestHelpers.CreateAudioWithCoverArtAsync(dir.RootPath, "in.mp3", "libmp3lame", "png", null, ct);
        var service = ws.AudioService;
        await using var input = File.OpenRead(path);
        var source = await service.ImportUploadAsync("in.mp3", input.Length, input, ct);
        Assert.NotNull(source.Cover);
        var wav = await service.ApplyEffectsAsync(source.Id, new AudioEffectsSettings { OutputFormat = AudioOutputFormat.Wav }, ct);
        Assert.Same(source.Cover, wav.Cover);
        var outputs = new[]
        {
            await service.ConvertToMp3Async(wav.Id, ct),
            await service.ApplyEffectsAsync(source.Id, AudioEffectsSettings.Default, ct),
            await service.CutAsync(source.Id, new AudioCutSettings { StartSeconds = 0, EndSeconds = 0.75 }, ct)
        };
        foreach (var output in outputs)
        {
            Assert.Same(source.Cover, output.Cover);
            await FfmpegTestHelpers.AssertHasAttachedPictureStreamAsync(output.FullPath, ct, thumbnail: true);
            await using var encoded = File.OpenRead(output.FullPath);
            var reuploaded = await service.ImportUploadAsync("again.mp3", encoded.Length, encoded, ct);
            Assert.NotNull(reuploaded.Cover);
            Assert.InRange(Math.Abs((output.Duration - reuploaded.Duration).TotalSeconds), 0, 0.1);
        }
    }

    [FfmpegFact]
    public async Task ImportUploadAsync_TranscodeNearQuota_DoesNotDoubleCountUploadBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var aiffBytes = AudioTestFiles.GetAiffBytes(2.0);
        var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(TimeSpan.FromSeconds(2.0), AudioOutputFormat.Mp3);
        // Large enough for the uploaded AIFF + transcoded MP3, but smaller than 2x AIFF + MP3
        // so double-counting the staged upload bytes during transcode reservation would fail quota.
        var quotaBytes = aiffBytes.Length + estimatedMp3Bytes + 64 * 1024;
        Assert.True(quotaBytes < (2L * aiffBytes.Length) + estimatedMp3Bytes);

        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = quotaBytes / (1024.0 * 1024.0);
            o.UserQuotaMegabytes = o.GuestQuotaMegabytes;
        });
        using var testWs = new TestWorkspace(limits: limits);

        var stored = await SaveAsync(
            testWs.UserWorkspace,
            FakeBrowserFile.FromBytes("tight.aiff", aiffBytes, "audio/aiff"),
            ct);

        Assert.Equal(".mp3", stored.Extension);
        Assert.NotNull(stored.RetainedSourcePath);
        Assert.True(File.Exists(stored.FullPath));
        Assert.True(File.Exists(stored.RetainedSourcePath));
    }

    [Fact]
    public async Task ImportUploadAsync_SealedWorkspace_ThrowsWorkspaceMoving()
    {
        using var testWs = new TestWorkspace();
        testWs.UserWorkspace.SealForAdoption();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            SaveAsync(testWs.UserWorkspace, FakeBrowserFile.FromBytes("song.mp3", 1024), TestContext.Current.CancellationToken));

        Assert.Equal(UserFacingException.WorkspaceMoving().Message, ex.Message);
        AssertNoFilesOrStaging(testWs);
    }

    [FfmpegTheory]
    [InlineData("wav", ".wav")]
    [InlineData("mp3", ".mp3")]
    [InlineData("aiff", ".mp3")]
    public async Task ImportUploadAsync_SealedMidTransfer_StoresTrack(string format, string expectedExtension)
    {
        var ct = TestContext.Current.CancellationToken;
        using var tempDir = new TestDirectory();
        var bytes = format switch
        {
            "wav" => AudioTestFiles.GetWaveBytes(seconds: 0.5),
            "aiff" => AudioTestFiles.GetAiffBytes(seconds: 0.5),
            "mp3" => await File.ReadAllBytesAsync(
                await FfmpegTestHelpers.CreateMp3FromWaveAsync(tempDir.RootPath, "source.mp3", seconds: 0.5, ct),
                ct),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };

        using var testWs = new TestWorkspace();
        var sealedMidTransfer = false;
        await using var stream = new FirstReadHookStream(bytes, () =>
        {
            testWs.UserWorkspace.SealForAdoption();
            sealedMidTransfer = true;
        });

        var stored = await testWs.AudioService.ImportUploadAsync($"track.{format}", bytes.Length, stream, ct);

        Assert.True(sealedMidTransfer);
        Assert.Equal(expectedExtension, stored.Extension);
        Assert.True(File.Exists(stored.FullPath));
        Assert.Single(testWs.AudioService.GetTracks());
    }
}
