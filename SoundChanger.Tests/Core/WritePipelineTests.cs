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

[TestCategory(TestCategory.Unit)]
public class WritePipelineTests
{
    private static void AssertStagingEmpty(string rootPath)
    {
        var stagingRoot = Path.Combine(rootPath, UserWorkspace.StagingFolderName);
        if (Directory.Exists(stagingRoot))
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
        }
    }

    private static string[] AllFilesRecursively(string rootPath) =>
        Directory.Exists(rootPath)
            ? Directory.GetFiles(rootPath, "*", SearchOption.AllDirectories)
            : [];

    [Fact]
    public async Task Registration_ConcurrentReservationDoesNotEvictIdleGuest()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var idle = manager.CreateGuestWorkspace(out var idleKey);
        manager.AddTextFile(idle, "old.wav", new string('a', 160 * 1024));
        var writer = manager.CreateGuestWorkspace(out _);
        var other = manager.CreateGuestWorkspace(out _);
        long charged = -1;
        var pathProtected = false;
        Exception? error = null;
        writer.Changed += () =>
        {
            if (writer.UsedBytes == 0)
            {
                return;
            }

            charged = writer.CommittedBytes;
            pathProtected = writer.IsPathReserved(writer.Library.GetTracks().Single().FullPath);
            error = Record.Exception(() => other.ReserveWrite(40 * 1024).Dispose());
        };

        var track = await writer.WriteNewFileAsync(new WriteRequest(
            new AudioFile { FileNameWithoutExtension = "new" }, 200 * 1024, null,
            (area, _) =>
            {
                var path = area.GetPath("out.wav");
                File.WriteAllBytes(path, new byte[200 * 1024]);
                return Task.FromResult(new ProducedFile(path, new AudioMediaInfo(TimeSpan.FromSeconds(1), 44100, 1)));
            }), TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.True(manager.Instance.TryGet(idleKey, out _));
        Assert.Equal(track.SizeBytes, charged);
        Assert.True(pathProtected);
        Assert.False(writer.HasReservedPaths);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task Transcode_DoesNotReserveDiskTwiceForUploadedSource()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var bytes = AudioTestFiles.GetAiffBytes(1);
        var free = bytes.Length + 48 * 1024L;
        using var manager = new TestWorkspaceManager(
            limits: new() { MinFreeDiskMegabytes = 0 },
            availableFreeSpace: root => free - SoundChanger.Core.Utils.StorageFileHelper.GetDirectorySizeBytes(root));
        var writer = manager.CreateGuestWorkspace(out _);
        await using var stream = new MemoryStream(bytes);

        var track = await writer.AudioService.ImportUploadAsync("native.aiff", bytes.Length, stream,
            TestContext.Current.CancellationToken);

        Assert.Equal(bytes.Length, track.RetainedSourceSizeBytes);
        Assert.Equal(track.SizeBytes + bytes.Length, writer.CommittedBytes);
        Assert.Equal(0, writer.ReservedBytes);
    }

    [Fact]
    public void FinishedOutput_GrowthChargesQuotaButOnlyPendingWritesNeedFreeSpace()
    {
        long free = 32 * 1024;
        using var manager = new TestWorkspaceManager(limits: new() { MinFreeDiskMegabytes = 0 },
            availableFreeSpace: _ => free);
        var writer = manager.CreateGuestWorkspace(out _);
        var other = manager.CreateGuestWorkspace(out _);
        using var pending = other.ReserveWrite(4 * 1024);
        using var staging = writer.OpenStaging(16 * 1024);
        File.WriteAllBytes(staging.GetPath("out.wav"), new byte[24 * 1024]);
        free -= 24 * 1024;

        staging.AdjustToActualSize();

        Assert.Equal(24 * 1024, writer.CommittedBytes);
        Assert.Throws<UserFacingException>(() => other.ReserveWrite(4 * 1024 + 1));
        using var exact = other.ReserveWrite(4 * 1024);
    }

    [Fact]
    public void FinishedOutput_RejectedGrowthRestoresPendingBytesUntilCleanup()
    {
        long free = 1024;
        using var manager = new TestWorkspaceManager(limits: new() { MinFreeDiskMegabytes = 0 },
            availableFreeSpace: _ => free);
        var writer = manager.CreateGuestWorkspace(out _);
        using var other = manager.CreateGuestWorkspace(out _).ReserveWrite(256);

        using (var staging = writer.OpenStaging(512))
        {
            File.WriteAllBytes(staging.GetPath("out.wav"), new byte[900]);
            free -= 900;
            Assert.Throws<UserFacingException>(() => staging.AdjustToActualSize());
            Assert.Equal(512, writer.ReservedBytes);
            Assert.Equal(512, writer.PendingWriteBytes);
        }

        Assert.Equal(0, writer.PendingWriteBytes);
        Assert.Equal(0, writer.ReservedBytes);
    }

    [Fact]
    public void AdjustToActualSize_MissingStagingDoesNotReleaseQuota()
    {
        using var ws = new TestWorkspace();
        using var staging = ws.UserWorkspace.OpenStaging(123);
        Directory.Delete(staging.DirectoryPath);
        Assert.Throws<DirectoryNotFoundException>(() => staging.AdjustToActualSize());
        Assert.Equal(123, ws.UserWorkspace.ReservedBytes);
        Assert.True(ws.UserWorkspace.IsPathReserved(staging.DirectoryPath));
    }

    [Fact]
    public async Task Render_HoldsReservationUntilRegistered()
    {
        using var ws = new TestWorkspace();
        var workspace = ws.UserWorkspace;
        long reservedBeforeRegistration = -1;
        long chargedAtRegistration = -1;
        workspace.Changed += () =>
        {
            if (workspace.UsedBytes > 0)
            {
                chargedAtRegistration = workspace.CommittedBytes;
            }
        };

        var track = await workspace.WriteNewFileAsync(new WriteRequest(
            new AudioFile { FileNameWithoutExtension = "render" }, 1024, AudioJobKind.Processing,
            (area, _) =>
            {
                Assert.Equal(1024, workspace.CommittedBytes);
                var path = AudioTestFiles.WriteWave(area.DirectoryPath, "out.wav", 0.3);
                Assert.Equal(0, workspace.UsedBytes);
                return Task.FromResult(new ProducedFile(path, Info: null));
            })
        {
            ValidateAfterProbe = (_, _) => reservedBeforeRegistration = workspace.ReservedBytes
        }, TestContext.Current.CancellationToken);

        Assert.True(track.SizeBytes > 1024);
        Assert.Equal(track.SizeBytes, reservedBeforeRegistration);
        Assert.Equal(track.SizeBytes, chargedAtRegistration);
        Assert.Equal(track.SizeBytes, workspace.UsedBytes);
        Assert.Equal(0, workspace.ReservedBytes);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task Upload_StagingBytesStayReservedUntilRegistration()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var manager = new TestWorkspaceManager(limits: new() { MaxConcurrentProcessingJobs = 1 });
        var blocker = manager.CreateGuestWorkspace(out _);
        var workspace = manager.CreateGuestWorkspace(out _);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chargedAtRegistration = 0L;
        workspace.Changed += () =>
        {
            if (workspace.JobState == AudioJobState.Queued)
            {
                queued.TrySetResult();
            }

            if (workspace.UsedBytes > 0)
            {
                chargedAtRegistration = workspace.CommittedBytes;
            }
        };
        var job = blocker.RunJobAsync(AudioJobKind.Processing, token =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(token);
        }, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var bytes = AudioTestFiles.GetAiffBytes(0.5);
        await using var stream = new MemoryStream(bytes);
        var upload = workspace.AudioService.ImportUploadAsync("native.aiff", bytes.Length, stream, ct);
        try
        {
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(bytes.Length, workspace.ReservedBytes);
            Assert.Equal(0, workspace.PendingWriteBytes);
            Assert.Equal(0, workspace.UsedBytes);
            Assert.True(workspace.HasReservedPaths);
        }
        finally
        {
            release.TrySetResult(true);
            await job;
        }

        var track = await upload;
        Assert.Equal(track.SizeBytes + bytes.Length, chargedAtRegistration);
        Assert.Equal(chargedAtRegistration, workspace.UsedBytes);
        Assert.Equal(0, workspace.ReservedBytes);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task Download_ConcurrentUploadFitsAndUsageShowsOnlyRegisteredTracks()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        var bytes = AudioTestFiles.GetWaveBytes(0.5);
        using var manager = new TestWorkspaceManager(limits: new()
        {
            GuestQuotaMegabytes = 2d * bytes.Length / (1 << 20),
            MaxDownloadMegabytes = (double)bytes.Length / (1 << 20)
        });
        var workspace = manager.CreateGuestWorkspace(out _);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Downloader.OnDownload = async (id, dir, token) =>
        {
            var path = AudioTestFiles.WriteWave(dir, "download.wav", 0.5);
            written.SetResult();
            await release.Task.WaitAsync(token);
            return (new YoutubeTrack { Id = id, Title = "Test" }, path);
        };
        var download = workspace.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct);
        try
        {
            await written.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(0, workspace.UsedBytes);
            await using var stream = new MemoryStream(bytes);
            await workspace.AudioService.ImportUploadAsync("second.wav", bytes.Length, stream, ct);
            Assert.Equal(bytes.Length, workspace.UsedBytes);
            Assert.Equal(workspace.QuotaBytes, workspace.CommittedBytes);
        }
        finally
        {
            release.TrySetResult();
            await download;
        }

        Assert.Equal(workspace.QuotaBytes, workspace.UsedBytes);
        Assert.Equal(0, workspace.ReservedBytes);
    }

    [Fact]
    public async Task Render_Success_RegistersFileAndLeavesNoStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var source = ws.AddWaveTrack("source.wav", seconds: 0.5, populateDuration: true);

        var rendered = await ws.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(volume: 0.9),
            ct);

        Assert.True(File.Exists(rendered.FullPath));
        Assert.Equal(Path.GetFullPath(ws.RootPath), Path.GetFullPath(Path.GetDirectoryName(rendered.FullPath)!));
        Assert.Contains(ws.AudioService.GetTracks(), t => t.Id == rendered.Id);
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
    }

    [Fact]
    public async Task Download_ActualSmallerThanEstimate_ReleasesDifference()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        ws.Downloader.OnDownload = (videoId, stagingDir, _) =>
        {
            var path = AudioTestFiles.WriteWave(stagingDir, $"{videoId}.wav", seconds: 0.5);
            return Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Downloaded" }, path));
        };

        long chargedAtRegistration = -1;
        ws.UserWorkspace.Changed += () =>
        {
            if (ws.UserWorkspace.UsedBytes > 0)
            {
                chargedAtRegistration = ws.UserWorkspace.CommittedBytes;
            }
        };
        var downloaded = await ws.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct);

        Assert.NotNull(downloaded);
        Assert.True(downloaded.SizeBytes < ws.UserWorkspace.Limits.MaxDownloadBytes);
        Assert.Equal(downloaded.SizeBytes, chargedAtRegistration);
        Assert.Equal(0, ws.UserWorkspace.ReservedBytes);
        Assert.Equal(downloaded.SizeBytes, ws.UserWorkspace.CommittedBytes);
        Assert.True(File.Exists(downloaded.FullPath));
        Assert.Equal(Path.GetFullPath(ws.RootPath), Path.GetFullPath(Path.GetDirectoryName(downloaded.FullPath)!));
        Assert.Single(ws.AudioService.GetTracks());
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task Upload_Success_RegistersFileAndLeavesNoStaging()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var bytes = AudioTestFiles.GetWaveBytes(0.5);
        await using var stream = new MemoryStream(bytes);

        var uploaded = await ws.AudioService.ImportUploadAsync("clip.wav", bytes.Length, stream, ct);

        Assert.True(File.Exists(uploaded.FullPath));
        Assert.Equal(Path.GetFullPath(ws.RootPath), Path.GetFullPath(Path.GetDirectoryName(uploaded.FullPath)!));
        Assert.Single(ws.AudioService.GetTracks());
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
    }

    [Fact]
    public async Task Migration_Success_RegistersFileAndLeavesNoStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        using var manager = new TestWorkspaceManager();
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = (UserWorkspace)manager.CreateUserWorkspace("google:migrate-ok", out var userKey);
        manager.AddWaveTrack(guest, "clip.wav", seconds: 0.5);

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        var migrated = Assert.Single(user.AudioService.GetTracks());
        Assert.True(File.Exists(migrated.FullPath));
        AssertStagingEmpty(user.RootPath);
        Assert.Empty(user.GetReservedPaths());
    }

    [Fact]
    public async Task Render_ProducerThrows_LeavesNoFilesAndReleasesReservations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var beforeUsed = ws.UserWorkspace.CommittedBytes;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ws.UserWorkspace.WriteNewFileAsync(
                new WriteRequest(
                    new AudioFile { FileNameWithoutExtension = "broken", Extension = ".wav", Kind = AudioFileKind.Effect },
                    EstimatedBytes: 4096,
                    AudioJobKind.Processing,
                    (staging, _) =>
                    {
                        File.WriteAllBytes(staging.GetPath("partial.wav"), new byte[1024]);
                        throw new InvalidOperationException("producer failed");
                    }),
                ct));

        Assert.Empty(AllFilesRecursively(ws.RootPath));
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        Assert.Equal(beforeUsed, ws.UserWorkspace.CommittedBytes);
    }

    [Fact]
    public async Task Download_ProducerThrows_LeavesNoFilesAndReleasesReservations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var beforeUsed = ws.UserWorkspace.CommittedBytes;
        ws.Downloader.OnDownload = (_, stagingDir, _) =>
        {
            File.WriteAllBytes(Path.Combine(stagingDir, "partial.part"), new byte[2048]);
            throw new IOException("network dropped");
        };

        await Assert.ThrowsAsync<IOException>(() => ws.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct));

        Assert.Empty(AllFilesRecursively(ws.RootPath));
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        Assert.Equal(beforeUsed, ws.UserWorkspace.CommittedBytes);
    }

    [Fact]
    public async Task Upload_ProducerThrows_LeavesNoFilesAndReleasesReservations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var beforeUsed = ws.UserWorkspace.CommittedBytes;
        await using var failingStream = new FailingStream();

        await Assert.ThrowsAsync<IOException>(() =>
            ws.AudioService.ImportUploadAsync("broken.wav", declaredSizeBytes: 2048, failingStream, ct));

        Assert.Empty(AllFilesRecursively(ws.RootPath));
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        Assert.Equal(beforeUsed, ws.UserWorkspace.CommittedBytes);
    }

    [Fact]
    public async Task Render_QuotaExceededAfterWrite_DeletesOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.01));
        var beforeUsed = ws.UserWorkspace.CommittedBytes;

        await Assert.ThrowsAsync<UserFacingException>(() =>
            ws.UserWorkspace.WriteNewFileAsync(
                new WriteRequest(
                    new AudioFile { FileNameWithoutExtension = "oversized", Extension = ".wav", Kind = AudioFileKind.Effect },
                    EstimatedBytes: 1024,
                    AudioJobKind.Processing,
                    (staging, _) =>
                    {
                        var path = staging.GetPath("out.wav");
                        File.WriteAllBytes(path, new byte[32 * 1024]);
                        return Task.FromResult(new ProducedFile(path, Info: null));
                    }),
                ct));

        Assert.Empty(AllFilesRecursively(ws.RootPath));
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        Assert.Equal(beforeUsed, ws.UserWorkspace.CommittedBytes);
    }

    [Fact]
    public async Task Download_QuotaExceededAfterWrite_DeletesOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace(limits: TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 0.01;
            o.MaxDownloadMegabytes = 0.002;
        }));
        var beforeUsed = ws.UserWorkspace.CommittedBytes;
        ws.Downloader.OnDownload = (videoId, stagingDir, _) =>
        {
            var path = Path.Combine(stagingDir, $"{videoId}.mp3");
            File.WriteAllBytes(path, new byte[32 * 1024]);
            return Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Too Big" }, path));
        };

        await Assert.ThrowsAsync<UserFacingException>(() => ws.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct));

        Assert.Empty(AllFilesRecursively(ws.RootPath));
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        Assert.Equal(beforeUsed, ws.UserWorkspace.CommittedBytes);
    }

    [Fact]
    public async Task Upload_ExceedsDeclaredSize_RejectsAndDeletesOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.005));
        var beforeUsed = ws.UserWorkspace.CommittedBytes;
        await using var stream = new MemoryStream(new byte[16 * 1024]);

        var error = await Assert.ThrowsAsync<UserFacingException>(() =>
            ws.AudioService.ImportUploadAsync("spoofed.wav", declaredSizeBytes: 512, stream, ct));
        Assert.Equal(UserFacingException.UnreadableAudio().Message, error.Message);

        Assert.Empty(AllFilesRecursively(ws.RootPath));
        AssertStagingEmpty(ws.RootPath);
        Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        Assert.Equal(beforeUsed, ws.UserWorkspace.CommittedBytes);
    }

    [Fact]
    public async Task Render_CallerCancelsAfterJobCompleted_StillRegisters()
    {
        using var ws = new TestWorkspace();
        using var cts = new CancellationTokenSource();

        var registered = await ws.UserWorkspace.WriteNewFileAsync(
            new WriteRequest(
                new AudioFile { FileNameWithoutExtension = "done", Extension = ".wav", Kind = AudioFileKind.Effect },
                EstimatedBytes: 4096,
                AudioJobKind.Processing,
                (staging, _) =>
                {
                    var path = AudioTestFiles.WriteWave(staging.DirectoryPath, "out.wav", seconds: 0.4);
                    cts.Cancel();
                    return Task.FromResult(new ProducedFile(path, Info: null));
                }),
            cts.Token);

        Assert.True(File.Exists(registered.FullPath));
        Assert.Single(ws.AudioService.GetTracks());
        AssertStagingEmpty(ws.RootPath);
    }

    [Fact]
    public async Task Download_CallerCancelsAfterJobCompleted_StillRegisters()
    {
        using var ws = new TestWorkspace();
        using var cts = new CancellationTokenSource();
        ws.Downloader.OnDownload = (videoId, stagingDir, _) =>
        {
            var path = AudioTestFiles.WriteWave(stagingDir, $"{videoId}.wav", seconds: 0.4);
            cts.Cancel();
            return Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Finished Download" }, path));
        };

        var registered = await ws.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", cts.Token);

        Assert.NotNull(registered);
        Assert.True(File.Exists(registered.FullPath));
        Assert.Single(ws.AudioService.GetTracks());
        AssertStagingEmpty(ws.RootPath);
    }

    [Fact]
    public async Task WriteNewFile_ProducerReturnsPathOutsideStaging_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        using var outsideDir = new TestDirectory();
        var outsideFile = outsideDir.WriteBytes("escape.wav", [1, 2, 3, 4]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ws.UserWorkspace.WriteNewFileAsync(
                new WriteRequest(
                    new AudioFile { FileNameWithoutExtension = "escape", Extension = ".wav", Kind = AudioFileKind.Original },
                    EstimatedBytes: 1024,
                    AudioJobKind.Processing,
                    (_, _) => Task.FromResult(new ProducedFile(outsideFile, Info: null))),
                ct));

        Assert.Empty(ws.AudioService.GetTracks());
        Assert.True(File.Exists(outsideFile));
        AssertStagingEmpty(ws.RootPath);
    }

    [Fact]
    public async Task Download_DownloaderReturnsPathOutsideStaging_ThrowsAndRegistersNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var outsideFile = Path.Combine(Path.GetTempPath(), $"sc-inf14-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(outsideFile, AudioTestFiles.GetWaveBytes(0.3), ct);

        try
        {
            ws.Downloader.OnDownload = (videoId, _, _) =>
                Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Escape" }, outsideFile));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ws.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct));

            Assert.Empty(ws.AudioService.GetTracks());
            AssertStagingEmpty(ws.RootPath);
            Assert.Empty(ws.UserWorkspace.GetReservedPaths());
        }
        finally
        {
            if (File.Exists(outsideFile))
            {
                File.Delete(outsideFile);
            }
        }
    }

    [Fact]
    public async Task Upload_SlowStream_DoesNotHoldProcessingSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        var limits = new AudioLimitsOptions { MaxConcurrentProcessingJobs = 1, MaxQueuedJobs = 0 };
        var scheduler = new AudioJobScheduler(limits, NullLogger<AudioJobScheduler>.Instance);
        using var uploadWs = new TestWorkspace(limits: limits, jobScheduler: scheduler);
        using var otherWs = new TestWorkspace(limits: limits, jobScheduler: scheduler);

        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = AudioTestFiles.GetWaveBytes(0.3);
        await using var slowStream = new GatedStream(bytes, readStarted, releaseRead);

        var uploadTask = uploadWs.AudioService.ImportUploadAsync("slow.wav", bytes.Length, slowStream, ct);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Another workspace must be able to run a Processing job immediately without hitting ServerBusy.
        var ranWithoutQueuing = await otherWs.UserWorkspace.RunJobAsync(
            AudioJobKind.Processing,
            _ => Task.FromResult(true),
            ct);
        Assert.True(ranWithoutQueuing);

        releaseRead.SetResult();
        try
        {
            await uploadTask;
        }
        catch (UserFacingException)
        {
            // ffprobe may be absent in non-ffmpeg environments; the slot invariant above is what matters.
        }
    }

    [Fact]
    public async Task Migration_PreservesParentIdMapping_AndDropsOverQuotaFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 10;
            o.UserQuotaMegabytes = 0.02; // ~20 KiB
        });
        using var manager = new TestWorkspaceManager(limits: limits);
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = manager.CreateUserWorkspace("google:parent-map", out var userKey);

        // Old big file that will be dropped by quota, plus newer small original + child version.
        var oldBigPath = Path.Combine(guest.RootPath, "big.mp3");
        Directory.CreateDirectory(guest.RootPath);
        await File.WriteAllBytesAsync(oldBigPath, new byte[18 * 1024], ct);
        File.SetLastWriteTimeUtc(oldBigPath, DateTime.UtcNow.AddMinutes(-10));
        guest.AudioService.AddTrack(AudioFile.FromFilePath(oldBigPath, guest.RootPath));

        var smallOrigPath = Path.Combine(guest.RootPath, "orig.mp3");
        await File.WriteAllBytesAsync(smallOrigPath, new byte[4 * 1024], ct);
        File.SetLastWriteTimeUtc(smallOrigPath, DateTime.UtcNow.AddMinutes(-2));
        var orig = guest.AudioService.AddTrack(AudioFile.FromFilePath(smallOrigPath, guest.RootPath));

        var childPath = Path.Combine(guest.RootPath, "child.mp3");
        await File.WriteAllBytesAsync(childPath, new byte[4 * 1024], ct);
        File.SetLastWriteTimeUtc(childPath, DateTime.UtcNow.AddMinutes(-1));
        guest.AudioService.AddTrack(AudioFile.FromFilePath(childPath, guest.RootPath) with
        {
            Kind = AudioFileKind.Effect,
            ParentId = orig.Id,
            SourceId = orig.SourceId,
            Edits = [new AudioEdit.Effects(AudioEffectsSettings.Default)]
        });

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.Equal(2, result.FilesMoved);
        Assert.Equal(1, result.FilesDroppedForQuota);

        var userOrig = Assert.Single(user.AudioService.GetTracks(AudioFileKind.Original));
        var userChild = Assert.Single(user.AudioService.GetTracks(AudioFileKind.Effect));
        Assert.Equal(userOrig.Id, userChild.ParentId);
    }

    [Fact]
    public async Task Migration_DoesNotWaitForUserJob()
    {
        var ct = TestContext.Current.CancellationToken;
        using var manager = new TestWorkspaceManager();
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = manager.CreateUserWorkspace("google:busy-user", out var userKey);
        manager.AddTextFile(guest, "guest.mp3", "guest-audio");

        var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseJob = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userJob = user.RunJobAsync(
            AudioJobKind.Processing,
            _ =>
            {
                jobStarted.TrySetResult();
                return releaseJob.Task;
            },
            ct);

        await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.Equal(1, result.FilesMoved);
        Assert.Single(user.AudioService.GetTracks());

        releaseJob.SetResult(true);
        await userJob;
    }

    [Fact]
    public async Task WriteNewFile_PinnedInputs_ReservesInputsDuringProduceAndReleasesAfter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var source = ws.AddWaveTrack("input.wav", seconds: 0.3);

        var pinnedDuringProduce = false;
        var produced = await ws.UserWorkspace.WriteNewFileAsync(
            new WriteRequest(
                new AudioFile { FileNameWithoutExtension = "output", Extension = ".wav", Kind = AudioFileKind.Effect },
                EstimatedBytes: 4096,
                AudioJobKind.Processing,
                async (staging, token) =>
                {
                    pinnedDuringProduce = ws.UserWorkspace.IsPathReserved(source.FullPath);
                    var outPath = staging.GetPath("out.wav");
                    await File.WriteAllBytesAsync(outPath, AudioTestFiles.GetWaveBytes(0.3), token);
                    return new ProducedFile(outPath, Info: null);
                })
            {
                PinnedInputs = [source.FullPath]
            },
            ct);

        Assert.True(pinnedDuringProduce);
        Assert.False(ws.UserWorkspace.IsPathReserved(source.FullPath));
        Assert.True(File.Exists(produced.FullPath));
    }

    [Fact]
    public async Task WriteNewFile_ProbesProducedFile_EvenWhenTemplateHasPositiveDuration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var actualWav = AudioTestFiles.GetWaveBytes(0.4);

        var stored = await ws.UserWorkspace.WriteNewFileAsync(
            new WriteRequest(
                new AudioFile
                {
                    FileNameWithoutExtension = "cloned",
                    Extension = ".wav",
                    Kind = AudioFileKind.Cut,
                    Duration = TimeSpan.FromSeconds(99)
                },
                EstimatedBytes: actualWav.Length,
                AudioJobKind.Processing,
                async (staging, token) =>
                {
                    var outPath = staging.GetPath("out.wav");
                    await File.WriteAllBytesAsync(outPath, actualWav, token);
                    return new ProducedFile(outPath, Info: null);
                }),
            ct);

        Assert.InRange(stored.Duration.TotalSeconds, 0.3, 0.5);
    }

    [Fact]
    public void CommitFiles_SkipFailed_WhenBeforeItemMoveThrows_RegistersAlreadyMovedFiles()
    {
        using var ws = new TestWorkspace();
        using var sourceDir = new TestDirectory();
        var firstSource = sourceDir.WriteBytes("first.mp3", [1, 2, 3, 4]);
        var secondSource = sourceDir.WriteBytes("second.mp3", [5, 6, 7, 8]);

        var items = new[]
        {
            new CommitItem(firstSource, new AudioFile { Id = 1, FileNameWithoutExtension = "first", Extension = ".mp3", Kind = AudioFileKind.Original }, Info: null),
            new CommitItem(secondSource, new AudioFile { Id = 2, FileNameWithoutExtension = "second", Extension = ".mp3", Kind = AudioFileKind.Original }, Info: null)
        };

        Assert.Throws<InvalidOperationException>(() =>
            ws.UserWorkspace.CommitFiles(
                items,
                register: moved => ws.AudioService.ImportTracks(moved),
                skipFailed: true,
                beforeItemMove: item =>
                {
                    if (item.Template.Id == 2)
                    {
                        throw new InvalidOperationException("Simulated mid-migration failure.");
                    }

                    return true;
                }));

        // First file was already moved and must be preserved in the destination library, not deleted.
        var kept = Assert.Single(ws.AudioService.GetTracks());
        Assert.True(File.Exists(kept.FullPath));
        // Second file never moved and must still exist at its source path.
        Assert.True(File.Exists(secondSource));
    }

    [Fact]
    public void CommitFiles_SkipFailed_WhenRegisterThrows_RollsBackMovedFilesInsteadOfDeleting()
    {
        using var ws = new TestWorkspace();
        using var sourceDir = new TestDirectory();
        var sourcePath = sourceDir.WriteBytes("guest.mp3", [9, 8, 7, 6]);

        var items = new[]
        {
            new CommitItem(sourcePath, new AudioFile { Id = 1, FileNameWithoutExtension = "guest", Extension = ".mp3", Kind = AudioFileKind.Original }, Info: null)
        };

        Assert.Throws<InvalidOperationException>(() =>
            ws.UserWorkspace.CommitFiles(
                items,
                register: _ => throw new InvalidOperationException("Simulated register failure."),
                skipFailed: true));

        Assert.Empty(ws.AudioService.GetTracks());
        Assert.True(File.Exists(sourcePath));
        Assert.Equal([9, 8, 7, 6], File.ReadAllBytes(sourcePath));
    }

    private sealed class FailingStream : Stream
    {
        private bool _sentFirstChunk;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 2048;
        public override long Position { get; set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirstChunk)
            {
                _sentFirstChunk = true;
                buffer.Span[..64].Fill(1);
                return ValueTask.FromResult(64);
            }

            throw new IOException("Simulated stream interruption");
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class GatedStream(
        byte[] payload,
        TaskCompletionSource readStarted,
        TaskCompletionSource releaseRead) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset == 0)
            {
                readStarted.TrySetResult();
                await releaseRead.Task.WaitAsync(cancellationToken);
            }

            var remaining = payload.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(remaining, buffer.Length);
            payload.AsMemory(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            return toCopy;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
