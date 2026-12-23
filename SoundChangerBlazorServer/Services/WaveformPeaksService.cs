using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Bounded, single-flight caching service for server-extracted waveform peak envelopes.
/// Cache entries are keyed by normalized path, last-write UTC ticks, file size, and bucket count,
/// with waiter-tracked cancellation and dedicated single-lane background warm-up.
/// </summary>
public sealed class WaveformPeaksService : IDisposable
{
    public const int DefaultCacheSizeLimit = 512;
    public const int MaxPendingWarmups = 8;
    public const int MaxPeakJobsPerWorkspace = 2;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);

    private readonly AudioJobScheduler _jobScheduler;
    private readonly AudioLimitsOptions _limits;
    private readonly Func<string, int, TimeSpan?, CancellationToken, Task<byte[]>> _extractor;
    private readonly ILogger<WaveformPeaksService> _logger;
    private readonly MemoryCache _cache;
    private readonly TimeSpan _cacheTtl;
    private readonly ConcurrentDictionary<PeakCacheKey, CancellableFlight<byte[]>> _inFlight = new();
    private readonly KeyedConcurrencyGate _workspaceGate = new(MaxPeakJobsPerWorkspace);
    private readonly SemaphoreSlim _warmupGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _pendingWarmups;
    private int _disposed;

    public WaveformPeaksService(
        AudioJobScheduler jobScheduler,
        AudioLimitsOptions limits,
        ILogger<WaveformPeaksService>? logger = null)
        : this(
            jobScheduler,
            limits,
            static (path, bucketCount, maxDuration, ct) =>
                WaveformPeaksExtractor.ExtractFromFileAsync(path, bucketCount, maxDuration, ct),
            DefaultCacheSizeLimit,
            DefaultCacheTtl,
            logger)
    {
    }

    internal WaveformPeaksService(
        AudioJobScheduler jobScheduler,
        AudioLimitsOptions limits,
        Func<string, int, TimeSpan?, CancellationToken, Task<byte[]>> extractor,
        int cacheSizeLimit = DefaultCacheSizeLimit,
        TimeSpan? cacheTtl = null,
        ILogger<WaveformPeaksService>? logger = null)
    {
        _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _logger = logger ?? NullLogger<WaveformPeaksService>.Instance;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = Math.Max(1, cacheSizeLimit)
        });
    }

    public async Task<byte[]> GetPeaksAsync(
        string fullPath,
        string? workspaceKey,
        int bucketCount = WaveformPeaksExtractor.DefaultBucketCount,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedPath = Path.GetFullPath(fullPath);
        var fileInfo = new FileInfo(normalizedPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"Audio file '{normalizedPath}' was not found.", normalizedPath);
        }

        var key = new PeakCacheKey(
            fileInfo.FullName,
            fileInfo.LastWriteTimeUtc.Ticks,
            fileInfo.Length,
            bucketCount);

        if (TryGetCached(key, out var cached))
        {
            return cached!;
        }

        return await CancellableFlight<byte[]>.RunAsync(
            _inFlight,
            key,
            ct => ExtractAndCacheAsync(key, normalizedPath, workspaceKey, bucketCount, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public void ScheduleWarmup(string? fullPath)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var pending = Interlocked.Increment(ref _pendingWarmups);
        if (pending > MaxPendingWarmups)
        {
            Interlocked.Decrement(ref _pendingWarmups);
            return;
        }

        _ = RunWarmupAsync(fullPath);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _cache.Dispose();
        _warmupGate.Dispose();
        _shutdownCts.Dispose();
    }

    private async Task<byte[]> ExtractAndCacheAsync(
        PeakCacheKey key,
        string fullPath,
        string? workspaceKey,
        int bucketCount,
        CancellationToken flightCt)
    {
        if (TryGetCached(key, out var cached))
        {
            return cached!;
        }

        var maxDuration = TimeSpan.FromTicks(Math.Max(_limits.MaxTrackDuration.Ticks, _limits.MaxOutputDuration.Ticks));

        Task<byte[]> RunOnPeaksLane(CancellationToken ct) =>
            _jobScheduler.RunUnscopedAsync(
                AudioJobKind.Peaks,
                jobCt => AsyncTimeout.RunJobAsync(
                    AudioJobKind.Peaks,
                    _limits,
                    innerCt => _extractor(fullPath, bucketCount, maxDuration, innerCt),
                    jobCt),
                ct);

        var peaks = workspaceKey is null
            ? await RunOnPeaksLane(flightCt).ConfigureAwait(false)
            : await _workspaceGate.RunAsync(workspaceKey, RunOnPeaksLane, flightCt).ConfigureAwait(false);

        if (!flightCt.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _cache.Set(key, peaks, new MemoryCacheEntryOptions
                {
                    SlidingExpiration = _cacheTtl,
                    Size = 1
                });
            }
            catch (ObjectDisposedException)
            {
                // Service disposed while extraction finished.
            }
        }

        return peaks;
    }

    private bool TryGetCached(PeakCacheKey key, out byte[]? peaks)
    {
        try
        {
            return _cache.TryGetValue(key, out peaks) && peaks is not null;
        }
        catch (ObjectDisposedException)
        {
            peaks = null;
            return false;
        }
    }

    private async Task RunWarmupAsync(string fullPath)
    {
        var acquired = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var token = _shutdownCts.Token;
            await _warmupGate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;

            await GetPeaksAsync(fullPath, workspaceKey: null, WaveformPeaksExtractor.DefaultBucketCount, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException
            or FileNotFoundException
            or DirectoryNotFoundException
            or IOException
            or UnauthorizedAccessException
            or UserFacingException
            or ObjectDisposedException)
        {
            // Warm-up is best-effort; ignore deleted files, cancellations, and limits.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Background waveform peak warm-up failed ({FileSummary}).",
                LogRedaction.Summarize(Path.GetFileName(fullPath)));
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _warmupGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            Interlocked.Decrement(ref _pendingWarmups);
        }
    }

    private readonly record struct PeakCacheKey(
        string NormalizedPath,
        long LastWriteUtcTicks,
        long LengthBytes,
        int BucketCount)
    {
        public bool Equals(PeakCacheKey other) =>
            LastWriteUtcTicks == other.LastWriteUtcTicks
            && LengthBytes == other.LengthBytes
            && BucketCount == other.BucketCount
            && StringComparer.OrdinalIgnoreCase.Equals(NormalizedPath, other.NormalizedPath);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(NormalizedPath),
                LastWriteUtcTicks,
                LengthBytes,
                BucketCount);
    }
}
