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
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Core;

public class AudioJobQueueTests
{
    private static async Task<(AudioJobQueue Queue, CancellationTokenSource Cts, Task Worker)> StartQueueAsync(
        AudioLimitsOptions? limits = null,
        TimeProvider? timeProvider = null,
        Func<Exception, AudioJobOperation, string>? formatError = null)
    {
        var queue = new AudioJobQueue(
            limits ?? new AudioLimitsOptions(),
            timeProvider ?? TimeProvider.System,
            NullLogger<AudioJobQueue>.Instance,
            formatError);
        var cts = new CancellationTokenSource();
        var worker = Task.Run(() => queue.RunAsync(cts.Token));
        await Task.Yield();
        return (queue, cts, worker);
    }

    private static async Task StopQueueAsync(AudioJobQueue queue, CancellationTokenSource cts, Task worker)
    {
        await cts.CancelAsync();
        try
        {
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cts.Dispose();
            queue.Dispose();
        }
    }

    [FfmpegTheory]
    [InlineData(false, 0.25)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task M4a_FileAndFinishedJobShowAverageBitrate(bool cut, double quality)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var (queue, cts, worker) = await StartQueueAsync();
        try
        {
            var source = ws.AddWaveTrack(seconds: 4, populateDuration: true);
            var handle = cut
                ? queue.EnqueueCut(ws.UserWorkspace, source, new AudioCutSettings
                    { EndSeconds = 3, OutputFormat = AudioOutputFormat.M4a, Mp3BitrateKbps = 256 })
                : queue.EnqueueApplyEffects(ws.UserWorkspace, source, new AudioEffectsSettings
                    { Quality = quality, OutputFormat = AudioOutputFormat.M4a, Mp3BitrateKbps = 256 });
            var job = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(AudioJobStatus.Completed, job.Status);
            var file = Assert.IsType<AudioFile>(ws.AudioService.TryGetById(job.ResultTrackId!.Value));
            var average = await FfmpegTestHelpers.ProbeFileBitrateKbpsAsync(file.FullPath, ct);
            var tag = file.FileNameWithoutExtension.Split("_m4a-")[1].Split('k')[0];
            Assert.InRange(int.Parse(tag, System.Globalization.CultureInfo.InvariantCulture), average * 0.95, average * 1.05);
            Assert.EndsWith($"M4A {tag}k", job.Summary);
            Assert.True(file.SizeBytes <= AudioSizeEstimator.EstimateBytes(file.Duration, AudioOutputFormat.M4a,
                256, quality, 44_100, file.Channels));
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [FfmpegFact]
    public async Task ApplyCutApply_PublishesReadyFilesAndReplaysOriginalWithoutMp3Loss()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace();
        var (queue, cts, worker) = await StartQueueAsync();
        try
        {
            async Task<AudioFile> Ready(AudioJobHandle handle)
            {
                var job = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(15), ct);
                Assert.Equal(AudioJobStatus.Completed, job.Status);
                var version = Assert.IsType<AudioFile>(ws.AudioService.TryGetById(job.ResultTrackId!.Value));
                Assert.True(File.Exists(version.FullPath));
                Assert.Equal(version.AudioUrl, job.ResultDownloadUrl);
                return version;
            }

            var original = ws.AddWaveTrack(seconds: 2);
            var effects = new AudioEffectsSettings { Volume = 0.6, BassGainDb = 2, Mp3BitrateKbps = 96 };
            var first = await Ready(queue.EnqueueApplyEffects(ws.UserWorkspace, original, effects));
            var trim = TestAudioData.Mp3Cut(0.25, 1.25, fadeInSeconds: 0.1, fadeOutSeconds: 0.2);
            var cut = await Ready(queue.EnqueueCut(ws.UserWorkspace, first, trim));
            var cutBytes = await File.ReadAllBytesAsync(cut.FullPath, ct);
            Assert.True(first.IsMp3 && cut.IsMp3);

            // A deleted intermediate must not be required to reproduce the edit chain.
            ws.AudioService.DeleteTrack(first.Id);
            var final = await Ready(queue.EnqueueApplyEffects(ws.UserWorkspace, cut, TestAudioData.WavEffects()));
            Assert.Equal(cut.Id, final.ParentId);
            Assert.Equal(original.SourceId, final.SourceId);
            Assert.Equal(3, final.Edits.Count);
            Assert.Equal(TimeSpan.FromSeconds(1), final.Duration);
            Assert.Equal(cutBytes, await File.ReadAllBytesAsync(cut.FullPath, ct));

            // Branch with WAV intermediates. Both paths must emit identical PCM.
            var branch = await Ready(queue.EnqueueApplyEffects(ws.UserWorkspace, original,
                effects with { OutputFormat = AudioOutputFormat.Wav }));
            var reference = await Ready(queue.EnqueueCut(ws.UserWorkspace, branch,
                trim with { OutputFormat = AudioOutputFormat.Wav }));
            Assert.Equal(await File.ReadAllBytesAsync(reference.FullPath, ct),
                await File.ReadAllBytesAsync(final.FullPath, ct));
            Assert.Equal(AudioTestFiles.GetWaveBytes(2), await File.ReadAllBytesAsync(original.FullPath, ct));
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task EnqueueYoutubeDownload_RunsOutsideCallerAndReportsProgress()
    {
        var clock = TestClock.Create();
        var limits = new AudioLimitsOptions { MaxPendingJobsPerWorkspaceLane = 5 };
        var (queue, cts, worker) = await StartQueueAsync(limits, clock);

        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedNotifications = 0;

            using var ws = new TestWorkspace(limits: limits, clock: clock);
            ws.UserWorkspace.Changed += () => Interlocked.Increment(ref observedNotifications);
            ws.Downloader.OnDownloadWithProgress = async (videoId, dir, progress, ct) =>
            {
                started.TrySetResult();
                progress?.Report(new AudioJobProgress(10, TimeSpan.FromSeconds(9), "Downloading"));
                // Burst within 250ms throttle window should be coalesced.
                progress?.Report(new AudioJobProgress(20, TimeSpan.FromSeconds(8), "Downloading"));
                progress?.Report(new AudioJobProgress(30, TimeSpan.FromSeconds(7), "Downloading"));

                clock.Advance(TimeSpan.FromMilliseconds(300));
                progress?.Report(new AudioJobProgress(65, TimeSpan.FromSeconds(3), "Downloading"));

                await release.Task.WaitAsync(ct);

                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.5);
                return (new YoutubeTrack { Id = videoId, Title = "Async Track" }, file);
            };

            var handle = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "dQw4w9WgXcQ", "Async Track");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Workspace reports active jobs while running (protects against eviction).
            Assert.True(ws.UserWorkspace.HasActiveJobs);
            Assert.True(ws.UserWorkspace.HasWorkInFlight);

            // Deduplicating same videoId returns the same active handle.
            var duplicate = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "dQw4w9WgXcQ", "Async Track");
            Assert.Equal(handle.Id, duplicate.Id);

            release.SetResult();
            var completed = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(AudioJobStatus.Completed, completed.Status);
            Assert.Equal(100.0, completed.Percent);
            Assert.NotNull(completed.ResultTrackId);
            Assert.False(ws.UserWorkspace.HasActiveJobs);
            Assert.True(observedNotifications >= 3);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task PerWorkspaceLaneQueue_ExecutesSequentiallyAndEnforcesLocalCap()
    {
        var limits = new AudioLimitsOptions
        {
            MaxConcurrentDownloads = 3,
            MaxPendingJobsPerWorkspaceLane = 2
        };
        var (queue, cts, worker) = await StartQueueAsync(limits);

        try
        {
            var activeDownloads = 0;
            var maxObservedConcurrent = 0;
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var order = new List<string>();

            using var ws = new TestWorkspace(limits: limits);
            ws.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
            {
                var current = Interlocked.Increment(ref activeDownloads);
                maxObservedConcurrent = Math.Max(maxObservedConcurrent, current);
                lock (order)
                {
                    order.Add(videoId);
                }

                if (videoId == "aaaaaaaaaaa")
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                }

                Interlocked.Decrement(ref activeDownloads);
                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
                return (new YoutubeTrack { Id = videoId, Title = videoId }, file);
            };

            var first = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "aaaaaaaaaaa", "Track A");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var second = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "bbbbbbbbbbb", "Track B");

            // 3rd job in same lane exceeds MaxPendingJobsPerWorkspaceLane = 2.
            var ex = Assert.Throws<UserFacingException>(() =>
                queue.EnqueueYoutubeDownload(ws.UserWorkspace, "ccccccccccc", "Track C"));
            Assert.Contains("2 jobs queued", ex.Message, StringComparison.OrdinalIgnoreCase);

            releaseFirst.SetResult();
            var results = await Task.WhenAll(first.Completion, second.Completion)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.All(results, r => Assert.Equal(AudioJobStatus.Completed, r.Status));
            Assert.Equal(["aaaaaaaaaaa", "bbbbbbbbbbb"], order);
            // Fairness invariant: never more than 1 concurrent slot per workspace lane even with MaxConcurrentDownloads=3.
            Assert.Equal(1, maxObservedConcurrent);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task CancelJob_CancelsBothQueuedAndRunningJobsCleanly()
    {
        var limits = new AudioLimitsOptions { MaxPendingJobsPerWorkspaceLane = 5 };
        var (queue, cts, worker) = await StartQueueAsync(limits);

        try
        {
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondExecuted = false;

            using var ws = new TestWorkspace(limits: limits);
            ws.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
            {
                if (videoId == "aaaaaaaaaaa")
                {
                    firstStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                else
                {
                    secondExecuted = true;
                }

                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
                return (new YoutubeTrack { Id = videoId, Title = videoId }, file);
            };

            var first = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "aaaaaaaaaaa", "Running");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var second = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "bbbbbbbbbbb", "Queued");

            // Cancel queued job first -> transitions immediately without ever starting.
            Assert.True(ws.UserWorkspace.CancelJob(second.Id));
            var secondDone = await second.Completion.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(AudioJobStatus.Cancelled, secondDone.Status);

            // Cancel running job -> propagates CT and cleans up.
            Assert.True(ws.UserWorkspace.CancelJob(first.Id));
            var firstDone = await first.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(AudioJobStatus.Cancelled, firstDone.Status);

            Assert.False(secondExecuted);
            Assert.False(ws.UserWorkspace.HasActiveJobs);
            Assert.Equal(0, queue.GlobalPendingCount);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task HistoryCap_AndUnexpectedErrorRedaction_AreEnforced()
    {
        var limits = new AudioLimitsOptions
        {
            MaxPendingJobsPerWorkspaceLane = 5,
            MaxJobHistoryPerWorkspace = 2
        };
        var (queue, cts, worker) = await StartQueueAsync(
            limits,
            formatError: (_, _) => "Safe redacted failure (ref: abc12345).");

        try
        {
            using var ws = new TestWorkspace(limits: limits);
            ws.Downloader.OnDownloadWithProgress = (_, _, _, _) =>
                throw new InvalidOperationException("Secret internal path C:\\secrets\\key.pfx");

            var j1 = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "aaaaaaaaaaa", "One");
            var r1 = await j1.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(AudioJobStatus.Failed, r1.Status);
            Assert.Equal("Safe redacted failure (ref: abc12345).", r1.ErrorMessage);
            Assert.DoesNotContain("secrets", r1.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            var j2 = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "bbbbbbbbbbb", "Two");
            await j2.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var j3 = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "ccccccccccc", "Three");
            await j3.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var history = ws.UserWorkspace.GetJobs();
            Assert.Equal(2, history.Count);
            Assert.Equal(["Three", "Two"], history.Select(h => h.Title).ToArray());

            Assert.True(ws.UserWorkspace.DismissJob(j2.Id));
            Assert.Single(ws.UserWorkspace.GetJobs());

            Assert.Equal(1, ws.UserWorkspace.ClearFinishedJobs());
            Assert.Empty(ws.UserWorkspace.GetJobs());
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task SourceDeletedWhileQueued_FailsWithSafeUserFacingMessage()
    {
        var limits = new AudioLimitsOptions { MaxPendingJobsPerWorkspaceLane = 5 };
        var (queue, cts, worker) = await StartQueueAsync(limits);

        try
        {
            using var ws = new TestWorkspace(limits: limits);
            var track1 = ws.AddWaveTrack("one.wav", seconds: 0.5);
            var track2 = ws.AddWaveTrack("two.wav", seconds: 0.5);

            // Queue two jobs: delete track2 immediately while first is still processing or before second starts.
            ws.AudioService.DeleteTrack(track2.Id);
            var handle = queue.EnqueueApplyEffects(
                ws.UserWorkspace,
                track2,
                AudioEffectsSettings.Default with { OutputFormat = AudioOutputFormat.Wav });

            var result = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(AudioJobStatus.Failed, result.Status);
            Assert.Equal(UserFacingException.SourceTrackDeleted().Message, result.ErrorMessage);
            Assert.NotNull(ws.AudioService.TryGetById(track1.Id));
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task SealedWorkspace_RejectsNewEnqueues()
    {
        var (queue, cts, worker) = await StartQueueAsync();
        try
        {
            using var ws = new TestWorkspace();
            ws.UserWorkspace.SealForAdoption();

            var ex = Assert.Throws<UserFacingException>(() =>
                queue.EnqueueYoutubeDownload(ws.UserWorkspace, "dQw4w9WgXcQ"));
            Assert.Equal(UserFacingException.WorkspaceMoving().Message, ex.Message);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public void AudioJobSummaryFormatter_DescribesOperationsAndParametersClearly()
    {
        Assert.Equal(
            "Audio from YouTube (dQw4w9WgXcQ)",
            AudioJobSummaryFormatter.ForYoutubeDownload("dQw4w9WgXcQ"));

        Assert.Equal(
            "Tempo 1.25x · Pitch 1.25x · Bass +6 dB → MP3 192k",
            AudioJobSummaryFormatter.ForEffects(new AudioEffectsSettings
            {
                Tempo = 1.25,
                Pitch = 1.25,
                BassGainDb = 6.0,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 192
            }));

        Assert.Equal(
            "No effect changes → WAV",
            AudioJobSummaryFormatter.ForEffects(AudioEffectsSettings.Default with
            {
                OutputFormat = AudioOutputFormat.Wav
            }));

        Assert.Equal(
            "No effect changes → FLAC",
            AudioJobSummaryFormatter.ForEffects(AudioEffectsSettings.Default with
            {
                OutputFormat = AudioOutputFormat.Flac
            }));

        Assert.Equal(
            "No effect changes → Opus 256k",
            AudioJobSummaryFormatter.ForEffects(AudioEffectsSettings.Default with
            {
                OutputFormat = AudioOutputFormat.Opus,
                Mp3BitrateKbps = 256
            }));

        Assert.Equal(
            "Quality 0.5x → MP3 160k",
            AudioJobSummaryFormatter.ForEffects(new AudioEffectsSettings { Quality = 0.5, Mp3BitrateKbps = 320 },
                new AudioMediaInfo(TimeSpan.FromSeconds(1), 44100, 2)));

        Assert.EndsWith("Opus 256k",
            AudioJobSummaryFormatter.ForCut(new AudioCutSettings { OutputFormat = AudioOutputFormat.Opus, Mp3BitrateKbps = 320 },
                new AudioMediaInfo(TimeSpan.FromSeconds(1), 44100, 1)));

        Assert.Equal(
            "No effect changes → M4A up to 192k",
            AudioJobSummaryFormatter.ForEffects(AudioEffectsSettings.Default with
            {
                OutputFormat = AudioOutputFormat.M4a,
                Mp3BitrateKbps = 192
            }));

        Assert.Equal(
            "Keep 0:15–1:30 · Fade 0.5s/0.5s → MP3 320k",
            AudioJobSummaryFormatter.ForCut(new AudioCutSettings
            {
                StartSeconds = 15,
                EndSeconds = 90,
                Mode = AudioCutMode.KeepSelection,
                FadeInSeconds = 0.5,
                FadeOutSeconds = 0.5,
                OutputFormat = AudioOutputFormat.Mp3,
                Mp3BitrateKbps = 320
            }));

        Assert.Equal(
            "Remove 0:30–0:45 · Splice 0.15s → WAV",
            AudioJobSummaryFormatter.ForCut(new AudioCutSettings
            {
                StartSeconds = 30,
                EndSeconds = 45,
                Mode = AudioCutMode.RemoveSelection,
                CrossfadeSeconds = 0.15,
                OutputFormat = AudioOutputFormat.Wav
            }));

        Assert.Equal(
            "WAV → MP3 192k",
            AudioJobSummaryFormatter.ForConvertToMp3(new AudioFile { Extension = ".wav" }));
    }

    [Fact]
    public async Task ConcurrentDuplicateEnqueues_DeduplicateAtomically()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (queue, cts, worker) = await StartQueueAsync();

        try
        {
            using var ws = new TestWorkspace();
            ws.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
                return (new YoutubeTrack { Id = videoId, Title = "Atomic Dedup" }, file);
            };

            var handles = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => queue.EnqueueYoutubeDownload(ws.UserWorkspace, "dQw4w9WgXcQ", "Atomic Dedup"))));

            Assert.Single(handles.Select(h => h.Id).Distinct());
            Assert.Equal(1, queue.GlobalPendingCount);

            gate.SetResult();
            var done = await handles[0].Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(AudioJobStatus.Completed, done.Status);
            Assert.Equal(1, ws.Downloader.DownloadCalls);
            Assert.Equal(0, queue.GlobalPendingCount);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task WorkspaceBusyAfterIdle_AllowsThePreviousJobToReleaseItsSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ObservableFakeTimeProvider();
        using var workspaces = new TestWorkspaceManager();
        var guest = workspaces.CreateGuestWorkspace(out var key);
        var (queue, cts, worker) = await StartQueueAsync(timeProvider: clock);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Model the gap between the workspace idle notification and scheduler slot release.
        var holder = workspaces.JobScheduler.RunAsync(key, AudioJobKind.Download, _ => release.Task, cancellationToken: ct);
        try
        {
            workspaces.Downloader.OnDownload = (id, dir, _) => Task.FromResult(
                (new YoutubeTrack { Id = id }, AudioTestFiles.WriteWave(dir, "ok.wav", seconds: 0.4)));
            var job = queue.EnqueueYoutubeDownload(guest, "aaaaaaaaaaa");
            await clock.WaitForTimerRegistrationAsync(ct);
            Assert.False(job.Completion.IsCompleted);
            release.SetResult(1);
            await holder;
            clock.Advance(TimeSpan.FromMilliseconds(100));
            var result = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(AudioJobStatus.Completed, result.Status);
            Assert.Equal(1, workspaces.Downloader.DownloadCalls);
        }
        finally
        {
            release.TrySetResult(1);
            await holder;
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CapacityWait_RetriesInOrderWithoutHoldingSlots_AndCanBeCancelled(bool perIp, bool cancel)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = TestClock.Create();
        var limits = new AudioLimitsOptions
        {
            MaxConcurrentDownloads = perIp ? 2 : 1,
            MaxLaneJobsPerGuestIp = 1,
            MaxQueuedJobs = 0
        };
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);
        var guest = workspaces.CreateGuestWorkspace(out var key);
        var (queue, cts, worker) = await StartQueueAsync(limits, clock);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = workspaces.JobScheduler.RunAsync("other", AudioJobKind.Download, _ => release.Task,
            cancellationToken: ct, clientKey: perIp ? "ip:" + guest.OwnerClientIp : null);
        try
        {
            workspaces.Downloader.OnDownload = (id, dir, _) => Task.FromResult(
                (new YoutubeTrack { Id = id }, AudioTestFiles.WriteWave(dir, "ok.wav", seconds: 0.4)));
            var rejected = await Assert.ThrowsAsync<UserFacingException>(() =>
                guest.AudioService.LoadYoutubeVideoAsync("aaaaaaaaaaa", ct));
            Assert.True(rejected.IsRetryableCapacity);

            var waits = System.Threading.Channels.Channel.CreateUnbounded<bool>();
            guest.Changed += () =>
            {
                if (guest.GetJobs().FirstOrDefault() is { Status: AudioJobStatus.Queued, IsWaitingForGlobalSlot: true })
                {
                    waits.Writer.TryWrite(true);
                }
            };
            var job = queue.EnqueueYoutubeDownload(guest, "bbbbbbbbbbb");
            async Task WaitForRetry() => await waits.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);

            await WaitForRetry();
            Assert.Equal(AudioJobState.Idle, guest.JobState);
            Assert.False(guest.HasReservedPaths);
            Assert.Null(Assert.Single(guest.GetJobs()).StartedUtc);
            Assert.Equal(0, workspaces.JobScheduler.GetQueuedCount(AudioJobKind.Download));
            if (cancel)
            {
                Assert.True(guest.CancelJob(job.Id));
            }
            else
            {
                foreach (var seconds in new[] { 2, 5, 10 })
                {
                    clock.Advance(TimeSpan.FromSeconds(seconds));
                    await WaitForRetry();
                }

                release.SetResult(1);
                await holder;
                // The retry delay holds neither a global permit nor this workspace's scheduler slot.
                await workspaces.JobScheduler.RunAsync(key, AudioJobKind.Download, _ => Task.FromResult(1),
                    cancellationToken: ct, clientKey: "ip:" + guest.OwnerClientIp);
                clock.Advance(TimeSpan.FromSeconds(9));
                Assert.Equal(0, workspaces.Downloader.DownloadCalls);
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            var result = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(cancel ? AudioJobStatus.Cancelled : AudioJobStatus.Completed, result.Status);
            Assert.Equal(cancel ? 0 : 1, workspaces.Downloader.DownloadCalls);
            Assert.Equal(0, queue.GlobalPendingCount);
        }
        finally
        {
            release.TrySetResult(1);
            await holder;
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task ForcedGuestMove_CancelsRunningAndQueuedJobsAndReportsCount()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = TestClock.Create();
        var limits = new AudioLimitsOptions { MaxConcurrentDownloads = 1 };
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);
        var guest = workspaces.CreateGuestWorkspace(out var key);
        var user = workspaces.CreateUserWorkspace("signed-in", out var userKey);
        var (queue, cts, worker) = await StartQueueAsync(limits, clock);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = workspaces.JobScheduler.RunAsync("other", AudioJobKind.Download, _ => release.Task, cancellationToken: ct);
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workspaces.Downloader.OnDownload = async (_, _, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            };
            var jobs = new[] { "aaaaaaaaaaa", "bbbbbbbbbbb", "ccccccccccc" }
                .Select(id => queue.EnqueueYoutubeDownload(guest, id)).ToArray();
            var manager = workspaces.Instance;
            var deferred = await manager.MoveGuestWorkspaceToUserAsync(key, userKey, ct);
            Assert.Equal(GuestAdoptionStatus.Deferred, deferred.Status);
            var pending = manager.Transfer.GetPendingAdoptionTask(key);
            Assert.NotNull(pending);

            // Start the download just before the deadline so its own timeout does not fire first.
            clock.Advance(manager.Transfer.AdoptionMaxWait - TimeSpan.FromSeconds(2));
            release.SetResult(1);
            await holder;
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            for (var i = 0; i < 50 && !pending.IsCompleted; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                await Task.Delay(10, ct);
            }

            await pending.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var results = await Task.WhenAll(jobs.Select(j => j.Completion)).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.All(results, result => Assert.Equal(AudioJobStatus.Cancelled, result.Status));
            Assert.True(guest.CloseToken.IsCancellationRequested);
            Assert.Equal(0, queue.GlobalPendingCount);
            Assert.Equal(3, user.AdoptionNotice?.JobsCancelled);
            var banner = AdoptionNoticeFormatter.FormatBanner(user.AdoptionNotice);
            Assert.Equal(AdoptionNoticeFormatter.WarningModifier, banner?.CssModifier);
            Assert.Contains("3 unfinished guest jobs", banner?.Text);
            await workspaces.JobScheduler.RunAsync("next", AudioJobKind.Download, _ => Task.FromResult(1),
                cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        finally
        {
            release.TrySetResult(1);
            await holder;
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task ProgressReports_StayMonotonicAndGlobalQueueWaitDoesNotStampStartedUtc()
    {
        var clock = TestClock.Create();
        var limits = new AudioLimitsOptions { MaxConcurrentDownloads = 1, MaxQueuedJobs = 5 };
        var sharedScheduler = new AudioJobScheduler(limits, NullLogger<AudioJobScheduler>.Instance);
        var (queue, cts, worker) = await StartQueueAsync(limits, clock);

        try
        {
            var ws1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ws1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ws2Queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ws2ProgressCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var ws1 = new TestWorkspace(limits: limits, clock: clock, jobScheduler: sharedScheduler);
            using var ws2 = new TestWorkspace(limits: limits, clock: clock, jobScheduler: sharedScheduler);

            ws1.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
            {
                ws1Started.TrySetResult();
                await ws1Release.Task.WaitAsync(ct);
                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
                return (new YoutubeTrack { Id = videoId, Title = "First" }, file);
            };

            ws2.UserWorkspace.Changed += () =>
            {
                var j = ws2.UserWorkspace.GetJobs().FirstOrDefault();
                if (j is { Status: AudioJobStatus.Queued, IsWaitingForGlobalSlot: true })
                {
                    ws2Queued.TrySetResult();
                }
            };

            ws2.Downloader.OnDownloadWithProgress = async (videoId, dir, progress, ct) =>
            {
                progress?.Report(new AudioJobProgress(99.0, null, AudioJobStages.Finalizing));
                clock.Advance(TimeSpan.FromMilliseconds(300));
                // Simulate a second yt-dlp postprocessor reporting 92% and a transient NA tick after 99%.
                progress?.Report(new AudioJobProgress(92.0, null, AudioJobStages.ConvertingToMp3));
                clock.Advance(TimeSpan.FromMilliseconds(300));
                progress?.Report(new AudioJobProgress(null, null, AudioJobStages.Downloading));
                ws2ProgressCheck.TrySetResult();
                await Task.Yield();
                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
                return (new YoutubeTrack { Id = videoId, Title = "Second" }, file);
            };

            var h1 = queue.EnqueueYoutubeDownload(ws1.UserWorkspace, "aaaaaaaaaaa", "First");
            await ws1Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var h2 = queue.EnqueueYoutubeDownload(ws2.UserWorkspace, "bbbbbbbbbbb", "Second");
            await ws2Queued.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var queuedSnap = Assert.Single(ws2.UserWorkspace.GetJobs());
            Assert.Equal(AudioJobStatus.Queued, queuedSnap.Status);
            Assert.True(queuedSnap.IsWaitingForGlobalSlot);
            Assert.Null(queuedSnap.StartedUtc);

            // Advance clock while queued, then release ws1 -> ws2 StartedUtc must reflect execution start, not queue time.
            clock.Advance(TimeSpan.FromSeconds(10));
            var expectedStart = clock.GetUtcNow();
            ws1Release.SetResult();

            await ws2ProgressCheck.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var runningSnap = Assert.Single(ws2.UserWorkspace.GetJobs());
            Assert.True(runningSnap.Percent >= 99.0);

            var done2 = await h2.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await h1.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.Equal(AudioJobStatus.Completed, done2.Status);
            Assert.NotNull(done2.StartedUtc);
            Assert.True(done2.StartedUtc >= expectedStart);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }

    [Fact]
    public async Task SealedWorkspace_FinishesAlreadyQueuedJobsAndRejectsNewEnqueues()
    {
        var limits = new AudioLimitsOptions { MaxPendingJobsPerWorkspaceLane = 5 };
        var (queue, cts, worker) = await StartQueueAsync(limits);

        try
        {
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var ws = new TestWorkspace(limits: limits);
            ws.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
            {
                if (videoId == "aaaaaaaaaaa")
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                }

                var file = AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.4);
                return (new YoutubeTrack { Id = videoId, Title = videoId }, file);
            };

            var first = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "aaaaaaaaaaa", "First");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var queuedBeforeSeal = queue.EnqueueYoutubeDownload(ws.UserWorkspace, "bbbbbbbbbbb", "Second");

            // Guest signs in -> workspace is sealed for deferred adoption.
            ws.UserWorkspace.SealForAdoption();

            // New enqueues are rejected, while already-queued jobs must finish cleanly.
            var ex = Assert.Throws<UserFacingException>(() =>
                queue.EnqueueYoutubeDownload(ws.UserWorkspace, "ccccccccccc", "Third"));
            Assert.Equal(UserFacingException.WorkspaceMoving().Message, ex.Message);

            releaseFirst.SetResult();

            var results = await Task.WhenAll(first.Completion, queuedBeforeSeal.Completion)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.All(results, r => Assert.Equal(AudioJobStatus.Completed, r.Status));
            Assert.Equal(2, ws.AudioService.GetTracks().Count);
        }
        finally
        {
            await StopQueueAsync(queue, cts, worker);
        }
    }
}
