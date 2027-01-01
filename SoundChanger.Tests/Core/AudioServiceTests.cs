using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class AudioServiceTests
{
    [Fact]
    public void AddTrack_AssignsMonotonicIdsAndReturnsRegisteredRecord()
    {
        using var testWs = new TestWorkspace();
        var service = testWs.AudioService;

        var first = service.AddTrack(TestAudioData.Metadata("one", sizeBytes: 1024));
        var second = service.AddTrack(TestAudioData.Metadata("two", sizeBytes: 2048));

        Assert.True(service.HasTracks);
        Assert.Equal(2, service.GetTracks().Count);
        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal("two", second.FileNameWithoutExtension);
        Assert.NotEqual(default, second.CreatedAt);
    }

    [Fact]
    public void AddTrack_UsesActualPlaybackAndRetainedFileSizes()
    {
        using var ws = new TestWorkspace();
        var path = ws.Directory.WriteBytes("recording.mp3", new byte[123]);
        ws.Directory.WriteBytes("recording.source", new byte[456]);
        var track = ws.AudioService.AddTrack(AudioFile.FromFilePath(path) with
        {
            RetainedSourceInfo = new AudioMediaInfo(TimeSpan.FromSeconds(1), 44100, 1),
            SizeBytes = 1
        });

        Assert.Equal(123, track.SizeBytes);
        Assert.Equal(579, ws.UserWorkspace.UsedBytes);
        ws.AudioService.DeleteTrack(track.Id);
        Assert.Equal(0, ws.UserWorkspace.UsedBytes);
    }

    [Fact]
    public void DeleteTrack_RemovesFileAndConvertedChildren()
    {
        using var testWs = new TestWorkspace();
        var onePath = Path.Combine(testWs.RootPath, "one.wav");
        var twoPath = Path.Combine(testWs.RootPath, "two.wav");
        var convertedPath = Path.Combine(testWs.RootPath, "two.mp3");
        File.WriteAllText(onePath, "one");
        File.WriteAllText(twoPath, "two");
        File.WriteAllText(convertedPath, "mp3");

        var service = testWs.AudioService;
        var first = service.AddTrack(TestAudioData.Metadata("one"));
        var second = service.AddTrack(TestAudioData.Metadata("two"));
        service.AddTrack(AudioFile.FromFilePath(convertedPath, testWs.RootPath) with
        {
            Kind = AudioFileKind.Converted,
            ParentId = second.Id
        });

        Assert.Equal(2, service.GetTracks().Count);

        long? bytesObservedOnChange = null;
        testWs.UserWorkspace.Changed += () => bytesObservedOnChange = testWs.UserWorkspace.UsedBytes;

        service.DeleteTrack(second.Id);

        Assert.False(File.Exists(twoPath));
        Assert.False(File.Exists(convertedPath));
        Assert.Equal(new FileInfo(onePath).Length, bytesObservedOnChange);
        Assert.Equal(new FileInfo(onePath).Length, testWs.UserWorkspace.UsedBytes);
        var remaining = Assert.Single(service.GetTracks());
        Assert.Equal(first.Id, remaining.Id);
    }

    [Fact]
    public void DeleteTrack_RejectsTrackWithActiveReservation()
    {
        using var testWs = new TestWorkspace();
        var track = testWs.AddWaveTrack("active.wav", seconds: 1.0);

        using var guard = testWs.UserWorkspace.ReserveWrite(0, track.FullPath);

        var ex = Assert.Throws<UserFacingException>(() => testWs.AudioService.DeleteTrack(track.Id));
        Assert.Contains("in use", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(track.FullPath));
        Assert.Single(testWs.AudioService.GetTracks());
    }

    [Fact]
    public void Changed_FailingSubscriberDoesNotBreakOtherSubscribersOrOperation()
    {
        using var testWs = new TestWorkspace();
        var secondCalled = 0;

        testWs.UserWorkspace.Changed += () => throw new InvalidOperationException("broken listener");
        testWs.UserWorkspace.Changed += () => Interlocked.Increment(ref secondCalled);

        var added = testWs.AddMetadataTrack("resilient");

        Assert.Equal(1, added.Id);
        Assert.Equal(1, secondCalled);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_AddsDownloadedFileToWorkspaceDirectory()
    {
        var downloader = new FakeYoutubeDownloader();
        using var testWs = new TestWorkspace(downloader: downloader);
        var path = AudioTestFiles.WriteWave(testWs.RootPath, "downloaded.wav");
        downloader.WithDownloadResult(
            TestYoutubeData.Track(
                title: "Downloaded title",
                channelTitle: "Artist - Topic",
                thumbnailUrl: "https://example.test/image.jpg"),
            path);
        var service = testWs.AudioService;

        var loaded = await service.LoadYoutubeVideoAsync("video-id", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.StartsWith(
            Path.Combine(Path.GetFullPath(testWs.RootPath), ".dl") + Path.DirectorySeparatorChar,
            downloader.LastOutputDirectory,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(service.GetTracks());
        Assert.Equal("video-id", loaded.VideoId);
        Assert.Equal("Downloaded title", loaded.Title);
        Assert.Equal("Artist", loaded.Author);
        Assert.Equal("https://example.test/image.jpg", loaded.ThumbnailUrl);
        Assert.Equal(AudioFileKind.Original, loaded.Kind);
        Assert.True(loaded.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_ReusesExistingOriginalTrack()
    {
        var downloader = new FakeYoutubeDownloader();
        using var testWs = new TestWorkspace(downloader: downloader);
        var path = AudioTestFiles.WriteWave(testWs.RootPath, "downloaded.wav");
        downloader.WithDownloadResult(new YoutubeTrack { Id = "video-id", Title = "Downloaded" }, path);
        var service = testWs.AudioService;
        var ct = TestContext.Current.CancellationToken;

        var first = await service.LoadYoutubeVideoAsync("video-id", ct);
        var second = await service.LoadYoutubeVideoAsync("video-id", ct);

        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Single(service.GetTracks());
        Assert.Equal(first!.Id, second!.Id);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_CleansStaleMissingTrackAndConvertedChildrenWithNotification()
    {
        var downloader = new FakeYoutubeDownloader();
        using var testWs = new TestWorkspace(downloader: downloader);
        var service = testWs.AudioService;
        var notifications = 0;
        testWs.UserWorkspace.Changed += () => Interlocked.Increment(ref notifications);

        var stale = testWs.AddWaveTrack("stale.wav", seconds: 1.0, videoId: "dQw4w9WgXcQ");
        var convertedPath = Path.Combine(testWs.RootPath, "stale.mp3");
        File.WriteAllText(convertedPath, "old-cache");
        service.AddTrack(AudioFile.FromFilePath(convertedPath, testWs.RootPath) with
        {
            Kind = AudioFileKind.Converted,
            ParentId = stale.Id
        });

        File.Delete(stale.FullPath);
        notifications = 0;

        await Assert.ThrowsAsync<UserFacingException>(() =>
            service.LoadYoutubeVideoAsync("dQw4w9WgXcQ", TestContext.Current.CancellationToken));

        Assert.Empty(service.GetTracks());
        Assert.False(File.Exists(convertedPath));
        Assert.True(notifications >= 1);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_SkipsProcessedVersionAndDownloadsOriginal()
    {
        var downloader = new FakeYoutubeDownloader();
        using var testWs = new TestWorkspace(downloader: downloader);
        var changedPath = AudioTestFiles.WriteWave(testWs.RootPath, "changed.wav");
        var originalPath = AudioTestFiles.WriteWave(testWs.RootPath, "original.wav");
        downloader.WithDownloadResult(new YoutubeTrack { Id = "dQw4w9WgXcQ", Title = "Original" }, originalPath);
        var service = testWs.AudioService;
        service.AddTrack(TestAudioData.Metadata(
            fileNameWithoutExtension: "changed",
            title: "Changed",
            videoId: "dQw4w9WgXcQ",
            isProcessed: true,
            sizeBytes: new FileInfo(changedPath).Length));

        var loaded = await service.LoadYoutubeVideoAsync("dQw4w9WgXcQ", TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Equal(2, service.GetTracks().Count);
        Assert.False(loaded.IsProcessed);
        Assert.Equal("Original", loaded.Title);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_ThrowsUserFacingWhenDownloadReturnsEmptyPath()
    {
        using var testWs = new TestWorkspace(downloader: new FakeYoutubeDownloader());

        await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.AudioService.LoadYoutubeVideoAsync("missing", TestContext.Current.CancellationToken));
        Assert.Empty(testWs.AudioService.GetTracks());
    }

    [Fact]
    public async Task ReEdit_UsesAdjustedTimelineAndProtectsOriginalUntilLastVersionIsDeleted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var service = ws.AudioService;
        var original = ws.AddWaveTrack(seconds: 1.5);
        var slow = await service.ApplyEffectsAsync(original.Id, TestAudioData.WavEffects(tempo: 0.5), ct);
        var splice = await service.CutAsync(slow.Id,
            TestAudioData.WavCut(1.6, 2.0, AudioCutMode.RemoveSelection, crossfadeSeconds: 0.1), ct);
        Assert.InRange(splice.Duration.TotalSeconds, 2.45, 2.55);
        var trim = await service.CutAsync(splice.Id, TestAudioData.WavCut(1.7, 2.2), ct);
        Assert.Equal(TimeSpan.FromSeconds(0.5), trim.Duration);
        service.DeleteTrack(splice.Id);
        service.DeleteTrack(slow.Id);
        Assert.Throws<UserFacingException>(() => service.DeleteTrack(original.Id));
        Assert.True(File.Exists(original.FullPath));

        var next = await service.ApplyEffectsAsync(trim.Id, TestAudioData.WavEffects(), ct);
        Assert.Equal(await File.ReadAllBytesAsync(trim.FullPath, ct), await File.ReadAllBytesAsync(next.FullPath, ct));
        service.DeleteTrack(trim.Id);
        service.DeleteTrack(next.Id);
        service.DeleteTrack(original.Id);
        Assert.Empty(ws.Files);
    }

    [Fact]
    public async Task ApplyEffectsAsync_CreatesEffectTrackInLibrary()
    {
        using var workspace = new TestWorkspace();
        var source = workspace.AddWaveTrack("source.wav", seconds: 1.5, title: "Source");

        var rendered = await workspace.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(tempo: 1.1),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, workspace.AudioService.GetTracks().Count);
        Assert.True(rendered.IsProcessed);
        Assert.Equal(AudioFileKind.Effect, rendered.Kind);
        Assert.Equal(source.Id, rendered.ParentId);
        Assert.True(rendered.CreatedAt >= source.CreatedAt);
        Assert.Contains("T-1.1_P-1_V-1_Q-1_wav", rendered.FileNameWithoutExtension);
        Assert.True(File.Exists(rendered.FullPath));
    }

    [Fact]
    public async Task ApplyEffectsAsync_StampsFreshCreatedAtTimestampDistinctFromSource()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var workspace = new TestWorkspace(clock: clock);
        var source = workspace.AddWaveTrack("source.wav", seconds: 1.0, title: "Source");

        clock.Advance(TimeSpan.FromMinutes(5));
        var rendered = await workspace.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(tempo: 1.1),
            TestContext.Current.CancellationToken);

        Assert.Equal(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero), source.CreatedAt);
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 12, 5, 0, TimeSpan.Zero), rendered.CreatedAt);
    }

    [Theory]
    [InlineData(double.NaN, 1.0)]
    [InlineData(0.5, double.PositiveInfinity)]
    [InlineData(-1.0, 1.0)]
    [InlineData(2.0, 1.0)]
    public async Task CutAsync_RejectsInvalidBoundsWithArgumentOutOfRangeException(double start, double end)
    {
        using var testWs = new TestWorkspace();
        var source = testWs.AddWaveTrack("source.wav", seconds: 2.0, populateDuration: true);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            testWs.AudioService.CutAsync(
                source.Id,
                new AudioCutSettings
                {
                    StartSeconds = start,
                    EndSeconds = end,
                    OutputFormat = AudioOutputFormat.Wav
                },
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApplyEffectsAsync_WithExplicitSourceId_TargetsSpecifiedTrack()
    {
        using var workspace = new TestWorkspace();
        var first = workspace.AddWaveTrack("first.wav", seconds: 1.5, title: "First Song");
        workspace.AddWaveTrack("second.wav", seconds: 1.5, title: "Second Song");

        var rendered = await workspace.AudioService.ApplyEffectsAsync(
            first.Id,
            TestAudioData.WavEffects(tempo: 1.2),
            TestContext.Current.CancellationToken);

        Assert.Equal("First Song", rendered.Title);
        Assert.Equal(first.Id, rendered.ParentId);
        Assert.True(rendered.IsProcessed);
    }

    [Fact]
    public async Task CutAsync_RegistersCutInUnifiedLibraryWithMetadataAndAllowsDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.7));
        var storageNotifications = 0;
        testWs.UserWorkspace.Changed += () => Interlocked.Increment(ref storageNotifications);

        var source = testWs.AddWaveTrack("source.wav", seconds: 3.0, title: "Original Song", populateDuration: true);
        var cut = await testWs.AudioService.CutAsync(source.Id, TestAudioData.WavCut(0.5, 1.0), ct);

        Assert.Equal(AudioFileKind.Cut, cut.Kind);
        Assert.Equal(source.Id, cut.ParentId);
        Assert.Equal("Original Song (Trimmed)", cut.Title);
        Assert.True(File.Exists(cut.FullPath));
        Assert.InRange(cut.Duration.TotalSeconds, 0.4, 0.6);
        Assert.Single(testWs.AudioService.GetTracks(AudioFileKind.Cut));
        Assert.Equal(2, testWs.AudioService.GetTracks().Count);
        Assert.True(storageNotifications >= 1);

        var beforeDelete = storageNotifications;
        testWs.AudioService.DeleteTrack(cut.Id);
        Assert.False(File.Exists(cut.FullPath));
        Assert.Empty(testWs.AudioService.GetTracks(AudioFileKind.Cut));
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.True(storageNotifications > beforeDelete);
    }

    [Fact]
    public async Task CutAsync_RejectsCutExceedingQuotaWithoutLeavingFileBehind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.30));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5, populateDuration: true);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.AudioService.CutAsync(source.Id, TestAudioData.WavCut(0.0, 1.0), ct));

        Assert.Single(testWs.Files);
        Assert.Empty(testWs.AudioService.GetTracks(AudioFileKind.Cut));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M4a_RejectsExportWhenOnlyTargetBitrateFitsQuota(bool cut)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.20));
        var path = AudioTestFiles.WritePcmWave(ws.RootPath, "source.wav", seconds: 1, sampleRate: 44_100, channels: 2);
        var source = ws.AudioService.AddTrack(AudioFile.FromFilePath(path, ws.RootPath) with
        {
            Duration = TimeSpan.FromSeconds(1),
            SampleRateHz = 44_100,
            Channels = 2
        });

        // About 33 KiB remain. A second at 128 kbps fits, full stereo AAC frames do not.
        var error = await Assert.ThrowsAsync<UserFacingException>(() => cut
            ? ws.AudioService.CutAsync(source.Id, new AudioCutSettings
            {
                EndSeconds = 0.9, OutputFormat = AudioOutputFormat.M4a, Mp3BitrateKbps = 128
            }, ct)
            : ws.AudioService.ApplyEffectsAsync(source.Id, new AudioEffectsSettings
            {
                OutputFormat = AudioOutputFormat.M4a, Mp3BitrateKbps = 128
            }, ct));

        Assert.Contains("Workspace storage limit", error.Message, StringComparison.Ordinal);
        Assert.Single(ws.Files);
        Assert.Single(ws.AudioService.GetTracks());
        Assert.Equal(0, ws.UserWorkspace.ReservedBytes);
        Assert.False(ws.UserWorkspace.IsPathReserved(source.FullPath));
    }

    [Fact]
    public async Task CutAsync_IsolatesCutsStrictlyPerWorkspace()
    {
        using var workspaces = new TestWorkspaceManager();
        var ct = TestContext.Current.CancellationToken;

        var wsA = workspaces.CreateGuestWorkspace(out _);
        var wsB = workspaces.CreateGuestWorkspace(out _);
        workspaces.AddWaveTrack(wsA, "songA.wav", seconds: 2.0);
        var trackB = workspaces.AddWaveTrack(wsB, "songB.wav", seconds: 2.0);

        var cutB = await wsB.AudioService.CutAsync(trackB.Id, TestAudioData.WavCut(0.2, 1.0), ct);

        Assert.Empty(wsA.AudioService.GetTracks(AudioFileKind.Cut));
        Assert.Single(wsB.AudioService.GetTracks(AudioFileKind.Cut));
        Assert.Throws<KeyNotFoundException>(() => wsA.AudioService.DeleteTrack(cutB.Id));
        Assert.True(File.Exists(cutB.FullPath));
    }

    [Fact]
    public void SeparateInstances_AreCompletelyIsolated()
    {
        using var workspaceA = new TestWorkspace();
        using var workspaceB = new TestWorkspace();

        workspaceA.AddMetadataTrack("a");

        Assert.True(workspaceA.AudioService.HasTracks);
        Assert.False(workspaceB.AudioService.HasTracks);
        Assert.Empty(workspaceB.AudioService.GetTracks());
    }

    [Fact]
    public void DeleteTrack_DoesNotReuseIdsForSubsequentFiles()
    {
        using var workspace = new TestWorkspace();

        var first = workspace.AddMetadataTrack("one");
        var second = workspace.AddMetadataTrack("two");
        workspace.AudioService.DeleteTrack(second.Id);
        var third = workspace.AddMetadataTrack("three");

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal(3, third.Id);
    }

    [Fact]
    public async Task ApplyEffectsAsync_RejectsOutputLongerThanLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxOutputDurationMinutes = 0.1));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5);

        // 1.5 s at 0.1x tempo renders 15 s, over the 6 s limit.
        var ex = await Assert.ThrowsAsync<UserFacingException>(() => testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(tempo: 0.1),
            TestContext.Current.CancellationToken));

        Assert.Contains("min", ex.Message, StringComparison.Ordinal);
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task ApplyEffectsAsync_RejectsWhenEstimatedOutputExceedsQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.35));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5);

        await Assert.ThrowsAsync<UserFacingException>(() => testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(),
            TestContext.Current.CancellationToken));

        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_DeletesDownloadedFileWhenActualSizeExceedsQuota()
    {
        // Quota 12 MB with MaxDownloadMegabytes 10 MB so the pre-check passes, then the
        // downloader writes a 13 MB file that triggers post-download quota cleanup.
        using var testWs = new TestWorkspace(
            limits: TestOptions.AudioLimits(o =>
            {
                o.GuestQuotaMegabytes = 12;
                o.MaxDownloadMegabytes = 10;
            }),
            downloader: FakeYoutubeDownloader.OversizedDownload(13 * 1024 * 1024));

        await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
        Assert.Empty(testWs.AudioService.GetTracks());
        Assert.Empty(testWs.UserWorkspace.GetReservedPaths());
        Assert.Equal(0, testWs.UserWorkspace.UsedBytes);
    }

    [Fact]
    public async Task WriteNewFileAsync_CompletesRegistrationEvenIfCallerCancelsAfterRender()
    {
        using var testWs = new TestWorkspace();
        using var cts = new CancellationTokenSource();
        var target = new AudioFile
        {
            Title = "Rendered",
            FileNameWithoutExtension = "rendered",
            Extension = ".wav",
            Kind = AudioFileKind.Effect
        };

        var registered = await testWs.UserWorkspace.WriteNewFileAsync(
            new WriteRequest(
                target,
                EstimatedBytes: 4096,
                AudioJobKind.Processing,
                (staging, _) =>
                {
                    var outputPath = staging.GetPath("out.wav");
                    AudioTestFiles.WriteWave(staging.DirectoryPath, "out.wav", seconds: 0.5);
                    // Cancel the caller's token right after writing completes (CORE-13).
                    cts.Cancel();
                    return Task.FromResult(new ProducedFile(outputPath, Info: null));
                }),
            cancellationToken: cts.Token);

        Assert.True(registered.Id > 0);
        Assert.True(File.Exists(registered.FullPath));
        Assert.True(registered.Duration > TimeSpan.Zero);
        Assert.Single(testWs.AudioService.GetTracks());
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_AndCutAsync_AllowReEditingProcessedMp3WithinMaxOutputDuration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o =>
        {
            o.MaxTrackDurationMinutes = 0.03; // 1.8 s
            o.MaxOutputDurationMinutes = 0.10; // 6.0 s
        }));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5, populateDuration: true);

        var processed = await testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new AudioEffectsSettings { Tempo = 0.5, OutputFormat = AudioOutputFormat.Mp3, Mp3BitrateKbps = 128 },
            ct);

        Assert.True(processed.IsProcessed);
        Assert.True(processed.Duration > testWs.UserWorkspace.Limits.MaxTrackDuration);

        var reEdited = await testWs.AudioService.ApplyEffectsAsync(
            processed.Id,
            new AudioEffectsSettings { Tempo = 1.0, Pitch = 1.1, OutputFormat = AudioOutputFormat.Mp3, Mp3BitrateKbps = 128 },
            ct);

        Assert.NotEqual(processed.Id, reEdited.Id);
        Assert.InRange(reEdited.Duration.TotalSeconds, 2.5, 3.6);

        var cut = await testWs.AudioService.CutAsync(processed.Id, TestAudioData.Mp3Cut(0.5, 2.5), ct);
        Assert.True(File.Exists(cut.FullPath));
        Assert.Equal(AudioFileKind.Cut, cut.Kind);
        Assert.InRange(cut.Duration.TotalSeconds, 1.8, 2.2);
    }

    [FfmpegTheory]
    [InlineData("webm")]
    [InlineData("m4a")]
    public async Task YoutubeAudio_KeepsNativeBytesAndSupportsEditing(string format)
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TestDirectory();
        using var ws = new TestWorkspace();
        var native = await FfmpegTestHelpers.CreateContainerAudioAsync(dir.RootPath, format, 1, ct);
        ws.Downloader.OnDownload = (videoId, staging, _) =>
        {
            var path = Path.Combine(staging, videoId + "." + format);
            File.Copy(native, path);
            return Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Tone" }, path));
        };

        var track = await ws.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct);
        Assert.NotNull(track);
        Assert.Equal("." + format, track.Extension);
        var cut = await ws.AudioService.CutAsync(track.Id, TestAudioData.WavCut(0.1, 0.6), ct);
        Assert.Equal(TimeSpan.FromSeconds(0.5), cut.Duration);
        Assert.Equal(await File.ReadAllBytesAsync(native, ct), await File.ReadAllBytesAsync(track.FullPath, ct));
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_CleansStagingOnFailureAndAvoidsRootFilenameCollision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var userUpload = testWs.AddMp3StubTrack("dQw4w9WgXcQ.mp3", sizeBytes: 1024);

        string? capturedStagingDir = null;
        testWs.Downloader.OnDownload = (_, stagingDir, _) =>
        {
            capturedStagingDir = stagingDir;
            File.WriteAllBytes(Path.Combine(stagingDir, "dQw4w9WgXcQ.webm"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(stagingDir, "dQw4w9WgXcQ.mp3.part"), new byte[512]);
            throw new OperationCanceledException("Simulated cancel");
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct));

        Assert.NotNull(capturedStagingDir);
        Assert.False(Directory.Exists(capturedStagingDir));
        Assert.Empty(testWs.UserWorkspace.GetReservedPaths());
        Assert.True(File.Exists(userUpload.FullPath));

        testWs.Downloader.OnDownload = (videoId, stagingDir, _) =>
        {
            capturedStagingDir = stagingDir;
            var path = Path.Combine(stagingDir, $"{videoId}.mp3");
            File.WriteAllBytes(path, new byte[4096]);
            return Task.FromResult((new YoutubeTrack { Id = videoId, Title = "Downloaded Song" }, path));
        };

        var loaded = await testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct);
        Assert.NotNull(loaded);
        Assert.False(Directory.Exists(capturedStagingDir));
        Assert.Equal(2, testWs.AudioService.GetTracks().Count);
        Assert.Equal("dQw4w9WgXcQ_2", loaded.FileNameWithoutExtension);
        Assert.True(File.Exists(loaded.FullPath));
        Assert.Equal(1024, new FileInfo(userUpload.FullPath).Length);
    }

    [FfmpegFact]
    public async Task ReEdit_UsesOriginalSampleRateUnlessQualityWasExplicitlyReduced()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var input = AudioTestFiles.WriteWave(ws.RootPath, "odd-rate.wav", 1, 37_800);
        var original = ws.AudioService.AddTrack(AudioFile.FromFilePath(input) with
        {
            Duration = TimeSpan.FromSeconds(1), Channels = 1, SampleRateHz = 37_800
        });
        var mp3 = await ws.AudioService.ApplyEffectsAsync(original.Id, AudioEffectsSettings.Default, ct);
        Assert.Equal(32_000, mp3.SampleRateHz);
        var full = await ws.AudioService.ApplyEffectsAsync(mp3.Id, TestAudioData.WavEffects(), ct);
        Assert.Equal(37_800, full.SampleRateHz);
        var reduced = await ws.AudioService.ApplyEffectsAsync(original.Id, new AudioEffectsSettings { Quality = 0.5 }, ct);
        var lower = await ws.AudioService.ApplyEffectsAsync(reduced.Id, TestAudioData.WavEffects(), ct);
        Assert.Equal(reduced.SampleRateHz, lower.SampleRateHz);
        Assert.True(lower.SampleRateHz < full.SampleRateHz);
    }

    [FfmpegFact]
    public async Task ConvertToMp3Async_Source37800Hz_RecordsSnappedSampleRate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var wavPath = AudioTestFiles.WriteWave(testWs.RootPath, "legacy37800.wav", seconds: 1.0, sampleRate: 37_800);
        var source = testWs.AudioService.AddTrack(AudioFile.FromFilePath(wavPath, testWs.RootPath) with
        {
            Title = "Legacy",
            Kind = AudioFileKind.Original,
            Duration = TimeSpan.FromSeconds(1.0),
            SampleRateHz = 37_800,
            Channels = 1
        });

        var converted = await testWs.AudioService.ConvertToMp3Async(source.Id, ct);
        var probed = await MediaProbe.ProbeOrThrowAsync(converted.FullPath, ct);

        Assert.Equal(32_000, converted.SampleRateHz);
        Assert.Equal(probed.SampleRateHz, converted.SampleRateHz);
    }

    [Fact]
    public async Task ApplyEffectsAsync_SealedWorkspace_ThrowsWorkspaceMoving()
    {
        using var workspace = new TestWorkspace();
        var source = workspace.AddWaveTrack("source.wav", seconds: 1.0, title: "Source");
        workspace.UserWorkspace.SealForAdoption();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            workspace.AudioService.ApplyEffectsAsync(
                source.Id,
                TestAudioData.WavEffects(tempo: 1.1),
                TestContext.Current.CancellationToken));

        Assert.Equal(UserFacingException.WorkspaceMoving().Message, ex.Message);
    }

    [FfmpegFact]
    public async Task Render_CallerCancelsMidEncode_LeavesNoFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var source = testWs.AddWaveTrack("long.wav", seconds: 60.0, populateDuration: true);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var encodeTask = testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new AudioEffectsSettings
            {
                Tempo = 0.25,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 192
            },
            cts.Token);

        // Wait until FFmpeg creates a partial output file in StagingArea (.dl/<guid>), then cancel mid-encode.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!encodeTask.IsCompleted && stopwatch.Elapsed < TimeSpan.FromSeconds(30))
        {
            var stagingFiles = Directory.GetFiles(testWs.RootPath, "*.mp3", SearchOption.AllDirectories);
            if (stagingFiles.Any(f => new FileInfo(f).Length > 0))
            {
                cts.Cancel();
                break;
            }

            await Task.Delay(15, ct);
        }

        Assert.True(cts.IsCancellationRequested, "Expected FFmpeg to create partial output in staging before finishing so cancellation runs mid-encode.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encodeTask);
        Assert.Single(testWs.Files);
        Assert.Empty(Directory.GetFiles(testWs.RootPath, "*.mp3", SearchOption.AllDirectories));
        Assert.Single(testWs.AudioService.GetTracks());
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_ReducedQualityMp3_UsesHonestBitrateInFileName()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var source = testWs.AddWaveTrack("song.wav", seconds: 1.0, title: "Song", populateDuration: true);

        var rendered = await testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new AudioEffectsSettings
            {
                Quality = 0.5,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 320
            },
            ct);

        Assert.Contains("mp3-160k", rendered.FileNameWithoutExtension, StringComparison.Ordinal);
        Assert.DoesNotContain("mp3-320k", rendered.FileNameWithoutExtension, StringComparison.Ordinal);
        Assert.Equal(22_050, rendered.SampleRateHz);
    }

    [FfmpegTheory]
    [InlineData(AudioOutputFormat.Flac, ".flac", "_flac")]
    [InlineData(AudioOutputFormat.Opus, ".opus", "_opus-256k")]
    public async Task ApplyEffectsAsync_ExportsFlacAndOpusToWorkspace(
        AudioOutputFormat format,
        string expectedExtension,
        string expectedTag)
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        // Mono source verifies Opus clamps 320k -> 256k in both filename and encoder.
        var path = AudioTestFiles.WritePcmWave(testWs.RootPath, "song.wav", seconds: 1.0, sampleRate: 44_100, channels: 1);
        var source = testWs.AudioService.AddTrack(AudioFile.FromFilePath(path, testWs.RootPath) with
        {
            Title = "Song",
            Duration = TimeSpan.FromSeconds(1.0),
            SampleRateHz = 44_100,
            Channels = 1
        });

        var rendered = await testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new AudioEffectsSettings
            {
                OutputFormat = format,
                Mp3BitrateKbps = 320
            },
            ct);

        Assert.Equal(expectedExtension, rendered.Extension);
        Assert.Contains(expectedTag, rendered.FileNameWithoutExtension, StringComparison.Ordinal);
        Assert.True(File.Exists(rendered.FullPath));
        Assert.True(rendered.SizeBytes > 0);
    }

    [FfmpegFact]
    public async Task ApplyEffectsAsync_ChainedEditAfterReducedQualityOpus_UsesReplayPipelineRate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var path = AudioTestFiles.WritePcmWave(testWs.RootPath, "song.wav", seconds: 1.0, sampleRate: 44_100, channels: 2);
        var source = testWs.AudioService.AddTrack(AudioFile.FromFilePath(path, testWs.RootPath) with
        {
            Title = "Song",
            Duration = TimeSpan.FromSeconds(1.0),
            SampleRateHz = 44_100,
            Channels = 2
        });

        // Edit 1: 44.1 kHz -> Quality 0.7 -> 32 kHz pipeline, Opus container reports 48 kHz.
        var opusVersion = await testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new AudioEffectsSettings
            {
                Quality = 0.7,
                OutputFormat = AudioOutputFormat.Opus,
                Mp3BitrateKbps = 256
            },
            ct);

        Assert.Equal(48_000, opusVersion.SampleRateHz);

        // Edit 2 on Opus version: replay runs 44.1 -> 32 -> 22.05 kHz, so MP3 caps at 160 kbps.
        var mp3Version = await testWs.AudioService.ApplyEffectsAsync(
            opusVersion.Id,
            new AudioEffectsSettings
            {
                Quality = 0.7,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 320
            },
            ct);

        Assert.Contains("mp3-160k", mp3Version.FileNameWithoutExtension, StringComparison.Ordinal);
        Assert.DoesNotContain("mp3-320k", mp3Version.FileNameWithoutExtension, StringComparison.Ordinal);
        Assert.Equal(22_050, mp3Version.SampleRateHz);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_AttachesFetchedThumbnailAsCoverArt()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeCover = new CoverArt([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);
        string? fetchedUrl = null;

        var downloader = new FakeYoutubeDownloader
        {
            OnDownload = (videoId, outputDirectory, _) =>
            {
                var path = AudioTestFiles.WriteWave(outputDirectory, $"{videoId}.wav", seconds: 1.0);
                var track = TestYoutubeData.Track(
                    id: videoId,
                    title: "Demo Track",
                    channelTitle: "Demo Artist - Topic",
                    thumbnailUrl: "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg");
                return Task.FromResult((track, path));
            },
            OnFetchThumbnail = (url, _) =>
            {
                fetchedUrl = url;
                return Task.FromResult<CoverArt?>(fakeCover);
            }
        };

        using var testWs = new TestWorkspace(downloader: downloader);
        var loaded = await testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct);

        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", fetchedUrl);
        Assert.Equal("Demo Track", loaded.Title);
        Assert.Equal("Demo Artist", loaded.Author);
        Assert.Same(fakeCover, loaded.Cover);
        Assert.Equal("/media/covers/" + fakeCover.Id, loaded.ArtworkUrl);
    }

    [FfmpegFact]
    public async Task WriteNewFileAsync_Mp3HitsFsLimit_ThrowsAndLeavesNoFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var source = testWs.AddWaveTrack("long180.wav", seconds: 180.0, populateDuration: true);
        var target = source with
        {
            Id = 0,
            DirectoryPath = testWs.RootPath,
            Extension = ".mp3",
            FileNameWithoutExtension = "truncated",
            Kind = AudioFileKind.Effect
        };

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.UserWorkspace.WriteNewFileAsync(
                new WriteRequest(
                    target,
                    EstimatedBytes: 1024,
                    AudioJobKind.Processing,
                    async (staging, token) =>
                    {
                        var outputPath = staging.GetPath("out.mp3");
                        var info = await AudioProcessor.ApplyEffectsAsync(
                            source.FullPath,
                            outputPath,
                            new AudioEffectsSettings
                            {
                                OutputFormat = AudioOutputFormat.Mp3,
                                Mp3BitrateKbps = 320
                            },
                            new AudioProcessingOptions(MaxOutputBytes: 1),
                            token);
                        return new ProducedFile(outputPath, info);
                    }),
                ct));

        Assert.Contains("size limit", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(testWs.Files);
        Assert.Empty(Directory.GetFiles(testWs.RootPath, "*.mp3", SearchOption.AllDirectories));
        Assert.Single(testWs.AudioService.GetTracks());
    }
}
