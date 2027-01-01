using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Jobs;

/// <summary>
/// Process-wide background job queue built on a bounded <see cref="Channel{T}"/>.
/// Decouples long-running audio downloads, effect renders, cuts, and MP3 conversions
/// from Blazor circuits while serializing per-(workspace, lane) FIFO work cleanly
/// into <see cref="AudioJobScheduler"/> without nesting <c>RunJobAsync</c>.
/// </summary>
public sealed class AudioJobQueue : IDisposable
{
    private const int MaxDirectLaneRaceRetries = 2;

    private readonly AudioLimitsOptions _limits;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AudioJobQueue> _logger;
    private readonly Func<Exception, AudioJobOperation, string> _formatUnexpectedError;
    private readonly int _maxGlobalPending;
    private readonly Channel<LaneDispatch> _channel;
    private readonly ConcurrentDictionary<long, Task> _activePumps = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextPumpId;
    private int _globalPendingCount;
    private int _disposed;

    public AudioJobQueue(
        AudioLimitsOptions limits,
        TimeProvider timeProvider,
        ILogger<AudioJobQueue> logger,
        Func<Exception, AudioJobOperation, string>? formatUnexpectedError = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _limits = limits;
        _timeProvider = timeProvider;
        _logger = logger;
        _formatUnexpectedError = formatUnexpectedError ?? DefaultFormatUnexpectedError;
        _maxGlobalPending = Math.Max(64, Math.Min(10_000, Math.Max(1, _limits.MaxQueuedJobs) * 4));
        _channel = Channel.CreateBounded<LaneDispatch>(new BoundedChannelOptions(_maxGlobalPending)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    internal int GlobalPendingCount => Volatile.Read(ref _globalPendingCount);

    public AudioJobHandle EnqueueYoutubeDownload(
        IUserWorkspace workspace,
        string videoId,
        string? title = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            throw new ArgumentException($"'{videoId}' is not a valid YouTube video ID.", nameof(videoId));
        }

        var concrete = RequireUserWorkspace(workspace);
        concrete.EnsureAcceptingNewWork();

        var displayTitle = string.IsNullOrWhiteSpace(title) ? $"YouTube ({videoId})" : title.Trim();
        return EnqueueCore(
            concrete,
            AudioJobKind.Download,
            AudioJobOperation.YoutubeDownload,
            displayTitle,
            summary: AudioJobSummaryFormatter.ForYoutubeDownload(videoId),
            sourceVideoId: videoId,
            sourceTrackId: null,
            execute: async (progress, ct) => await concrete.AudioService
                .LoadYoutubeVideoForQueuedJobAsync(videoId, progress, ct)
                .ConfigureAwait(false));
    }

    public AudioJobHandle EnqueueApplyEffects(
        IUserWorkspace workspace,
        AudioFile source,
        AudioEffectsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        var concrete = RequireUserWorkspace(workspace);
        concrete.EnsureAcceptingNewWork();

        var sourceId = source.Id;
        var displayTitle = string.IsNullOrWhiteSpace(source.Title) ? "Audio track" : source.Title;

        return EnqueueCore(
            concrete,
            AudioJobKind.Processing,
            AudioJobOperation.ApplyEffects,
            displayTitle,
            summary: AudioJobSummaryFormatter.ForEffects(settings, concrete.AudioService.GetQueuedInputInfo(source)),
            sourceVideoId: null,
            sourceTrackId: sourceId,
            execute: async (progress, ct) =>
            {
                if (concrete.AudioService.TryGetById(sourceId) is null)
                {
                    throw UserFacingException.SourceTrackDeleted();
                }

                return await concrete.AudioService
                    .ApplyEffectsForQueuedJobAsync(sourceId, settings, progress, ct)
                    .ConfigureAwait(false);
            });
    }

    public AudioJobHandle EnqueueCut(
        IUserWorkspace workspace,
        AudioFile source,
        AudioCutSettings settings)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        var concrete = RequireUserWorkspace(workspace);
        concrete.EnsureAcceptingNewWork();

        var sourceId = source.Id;
        var displayTitle = string.IsNullOrWhiteSpace(source.Title) ? "Audio track" : source.Title;

        return EnqueueCore(
            concrete,
            AudioJobKind.Processing,
            AudioJobOperation.Cut,
            displayTitle,
            summary: AudioJobSummaryFormatter.ForCut(settings, concrete.AudioService.GetQueuedInputInfo(source)),
            sourceVideoId: null,
            sourceTrackId: sourceId,
            execute: async (progress, ct) =>
            {
                if (concrete.AudioService.TryGetById(sourceId) is null)
                {
                    throw UserFacingException.SourceTrackDeleted();
                }

                return await concrete.AudioService
                    .CutForQueuedJobAsync(sourceId, settings, progress, ct)
                    .ConfigureAwait(false);
            });
    }

    public AudioJobHandle EnqueueConvertToMp3(
        IUserWorkspace workspace,
        AudioFile source)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(source);

        var concrete = RequireUserWorkspace(workspace);
        concrete.EnsureAcceptingNewWork();

        var sourceId = source.Id;
        var displayTitle = string.IsNullOrWhiteSpace(source.Title) ? "Audio track" : source.Title;

        return EnqueueCore(
            concrete,
            AudioJobKind.Processing,
            AudioJobOperation.ConvertToMp3,
            displayTitle,
            summary: AudioJobSummaryFormatter.ForConvertToMp3(source),
            sourceVideoId: null,
            sourceTrackId: sourceId,
            execute: async (progress, ct) =>
            {
                if (concrete.AudioService.TryGetById(sourceId) is null)
                {
                    throw UserFacingException.SourceTrackDeleted();
                }

                return await concrete.AudioService
                    .ConvertToMp3ForQueuedJobAsync(sourceId, progress, ct)
                    .ConfigureAwait(false);
            });
    }

    /// <summary>
    /// Runs the background dispatch loop until <paramref name="stoppingToken"/> is cancelled,
    /// draining active per-lane pumps cleanly on shutdown.
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _disposeCts.Token);
        var token = linked.Token;

        try
        {
            await foreach (var dispatch in _channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var pumpId = Interlocked.Increment(ref _nextPumpId);
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pump = RunLanePumpAsync(pumpId, dispatch, registered.Task, token);
                _activePumps[pumpId] = pump;
                registered.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            var remaining = _activePumps.Values.ToArray();
            if (remaining.Length > 0)
            {
                try
                {
                    await Task.WhenAll(remaining).ConfigureAwait(false);
                }
                catch
                {
                    // Individual pumps handle and record their own terminal states.
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }

    private AudioJobHandle EnqueueCore(
        UserWorkspace workspace,
        AudioJobKind lane,
        AudioJobOperation operation,
        string title,
        string? summary,
        string? sourceVideoId,
        int? sourceTrackId,
        Func<IProgress<AudioJobProgress>, CancellationToken, Task<AudioFile?>> execute)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw UserFacingException.ServerBusy();
        }

        if (!TryReserveGlobalPending())
        {
            throw UserFacingException.ServerBusy();
        }

        var entry = new WorkspaceJobEntry(
            lane,
            operation,
            title,
            summary,
            sourceVideoId,
            sourceTrackId,
            _timeProvider.GetUtcNow(),
            execute,
            onGlobalRelease: ReleaseGlobalPending);

        if (!workspace.JobStore.TryEnqueueOrReuse(entry, out var handle, out var reusedExisting, out var shouldSchedulePump))
        {
            entry.InvokeGlobalReleaseOnce();
            entry.CancelAndDisposeCts();
            throw UserFacingException.WorkspaceQueueFull(workspace.JobStore.MaxPendingPerLane);
        }

        if (reusedExisting)
        {
            entry.InvokeGlobalReleaseOnce();
            entry.CancelAndDisposeCts();
            return handle!;
        }

        if (shouldSchedulePump)
        {
            var dispatch = new LaneDispatch(workspace, lane);
            if (!_channel.Writer.TryWrite(dispatch))
            {
                workspace.JobStore.RollbackFailedDispatch(entry);
                throw UserFacingException.ServerBusy();
            }
        }

        return handle!;
    }

    private async Task RunLanePumpAsync(long pumpId, LaneDispatch dispatch, Task registered, CancellationToken stoppingToken)
    {
        var workspace = dispatch.Workspace;
        var store = workspace.JobStore;

        try
        {
            // Ensure _activePumps[pumpId] is populated before finally can remove it, even on synchronous exit.
            await registered.ConfigureAwait(false);

            while (store.TryDequeueNext(dispatch.Lane, out var entry))
            {
                if (entry is null)
                {
                    continue;
                }

                await ExecuteEntryAsync(workspace, store, entry, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            store.ResetPumpScheduled(dispatch.Lane);
            _logger.LogWarning(
                "AudioJobQueue lane pump ({Lane}) failed unexpectedly: {ExceptionType}",
                dispatch.Lane,
                ex.GetType().Name);
        }
        finally
        {
            _activePumps.TryRemove(pumpId, out _);
        }
    }

    private async Task ExecuteEntryAsync(
        UserWorkspace workspace,
        WorkspaceJobStore store,
        WorkspaceJobEntry entry,
        CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            workspace.CloseToken,
            entry.Token);
        var jobCt = linked.Token;

        var progress = new InlineProgress(p => store.ReportProgress(entry, p));

        try
        {
            var laneRetries = 0;
            var capacityRetries = 0;
            while (true)
            {
                // If an HTTP upload transcode currently holds this workspace's lane,
                // wait cleanly instead of colliding with AudioJobScheduler's single-slot gate.
                await workspace.WaitForLaneIdleAsync(entry.Lane, jobCt).ConfigureAwait(false);

                jobCt.ThrowIfCancellationRequested();
                if (capacityRetries > 0)
                {
                    store.EndCapacityWait(entry);
                }
                try
                {
                    var result = await entry.Execute(progress, jobCt).ConfigureAwait(false);
                    store.CompleteEntry(entry, AudioJobStatus.Completed, resultFile: result);
                    return;
                }
                catch (UserFacingException ex) when (
                    laneRetries < MaxDirectLaneRaceRetries
                    && ex.IsWorkspaceBusy
                    && !jobCt.IsCancellationRequested)
                {
                    // Idle is signalled just before the scheduler releases the workspace slot.
                    laneRetries++;
                    await Task.Delay(TimeSpan.FromMilliseconds(75), _timeProvider, jobCt).ConfigureAwait(false);
                }
                catch (UserFacingException ex) when (ex.IsRetryableCapacity)
                {
                    // The scheduler has released its slots. Keep FIFO position without holding a permit.
                    var seconds = capacityRetries++ switch { 0 => 2, 1 => 5, _ => 10 };
                    laneRetries = 0;
                    var delay = Task.Delay(TimeSpan.FromSeconds(seconds), _timeProvider, jobCt);
                    store.BeginCapacityWait(entry);
                    await delay.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (
            entry.CancelRequested
            || entry.Token.IsCancellationRequested
            || stoppingToken.IsCancellationRequested
            || workspace.IsClosed)
        {
            store.CompleteEntry(entry, AudioJobStatus.Cancelled);
        }
        catch (UserFacingException userFacing)
        {
            store.CompleteEntry(entry, AudioJobStatus.Failed, errorMessage: userFacing.Message);
        }
        catch (Exception ex)
        {
            var safeMessage = _formatUnexpectedError(ex, entry.Operation);
            store.CompleteEntry(entry, AudioJobStatus.Failed, errorMessage: safeMessage);
        }
        finally
        {
            entry.DisposeCts();
        }
    }

    private bool TryReserveGlobalPending()
    {
        while (true)
        {
            var current = Volatile.Read(ref _globalPendingCount);
            if (current >= _maxGlobalPending)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _globalPendingCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseGlobalPending()
    {
        while (true)
        {
            var current = Volatile.Read(ref _globalPendingCount);
            if (current <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _globalPendingCount, current - 1, current) == current)
            {
                return;
            }
        }
    }

    private static UserWorkspace RequireUserWorkspace(IUserWorkspace workspace) =>
        workspace as UserWorkspace
        ?? throw new InvalidOperationException("Background jobs require a concrete UserWorkspace instance.");

    public static string GetFallbackErrorMessage(AudioJobOperation operation) => operation switch
    {
        AudioJobOperation.YoutubeDownload => "Could not load this YouTube track.",
        AudioJobOperation.ApplyEffects => "Could not process the audio file. Please try again.",
        AudioJobOperation.Cut => "Could not cut the audio file.",
        AudioJobOperation.ConvertToMp3 => "Could not prepare the MP3 download.",
        _ => "The audio job failed. Please try again."
    };

    private static string DefaultFormatUnexpectedError(Exception _, AudioJobOperation operation) =>
        GetFallbackErrorMessage(operation);

    private readonly record struct LaneDispatch(UserWorkspace Workspace, AudioJobKind Lane);

    private sealed class InlineProgress(Action<AudioJobProgress> report) : IProgress<AudioJobProgress>
    {
        public void Report(AudioJobProgress value) => report(value);
    }
}
