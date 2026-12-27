using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Bounded, single-flight caching service for server-extracted waveform peak envelopes.
/// Cache entries are keyed by normalized path, last-write UTC ticks, file size, and bucket count,
/// with waiter-tracked cancellation and per-workspace concurrency limiting on the Peaks lane.
/// </summary>
public sealed class WaveformPeaksService : IDisposable
{
    public const int DefaultCacheSizeLimitKiB = 16 * 1024;
    public const int MaxPeakJobsPerWorkspace = 2;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);
    // Explicit counts are positive, so this key cannot collide with a fixed resolution.
    private const int AutoBucketCount = 0;

    private readonly AudioJobScheduler _jobScheduler;
    private readonly AudioLimitsOptions _limits;
    private readonly Func<string, int, TimeSpan?, CancellationToken, Task<byte[]>> _extractor;
    private readonly MemoryCache _cache;
    private readonly TimeSpan _cacheTtl;
    private readonly ConcurrentDictionary<PeakCacheKey, CancellableFlight<byte[]>> _inFlight = new();
    private readonly KeyedConcurrencyGate _workspaceGate = new(MaxPeakJobsPerWorkspace);
    private int _disposed;

    public WaveformPeaksService(
        AudioJobScheduler jobScheduler,
        AudioLimitsOptions limits)
        : this(
            jobScheduler,
            limits,
            static (path, bucketCount, maxDuration, ct) =>
                bucketCount == AutoBucketCount
                    ? WaveformPeaksExtractor.ExtractFromFileAsync(path, maxDuration, ct)
                    : WaveformPeaksExtractor.ExtractFromFileAsync(path, bucketCount, maxDuration, ct),
            DefaultCacheSizeLimitKiB,
            DefaultCacheTtl)
    {
    }

    internal WaveformPeaksService(
        AudioJobScheduler jobScheduler,
        AudioLimitsOptions limits,
        Func<string, int, TimeSpan?, CancellationToken, Task<byte[]>> extractor,
        int cacheSizeLimitKiB = DefaultCacheSizeLimitKiB,
        TimeSpan? cacheTtl = null)
    {
        _jobScheduler = jobScheduler ?? throw new ArgumentNullException(nameof(jobScheduler));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = Math.Max(1, cacheSizeLimitKiB)
        });
    }

    /// <summary>Chooses the peak count from the track duration during extraction.</summary>
    public Task<byte[]> GetPeaksAsync(
        string fullPath,
        string workspaceKey,
        CancellationToken cancellationToken = default) =>
        GetPeaksCoreAsync(fullPath, workspaceKey, AutoBucketCount, cancellationToken);

    /// <summary>Returns a fixed number of peaks, cached separately from automatic resolution.</summary>
    public Task<byte[]> GetPeaksAsync(
        string fullPath,
        string workspaceKey,
        int bucketCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        return GetPeaksCoreAsync(fullPath, workspaceKey, bucketCount, cancellationToken);
    }

    private async Task<byte[]> GetPeaksCoreAsync(
        string fullPath,
        string workspaceKey,
        int bucketCount,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedPath = Path.GetFullPath(fullPath);
        var fileInfo = new FileInfo(normalizedPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("Audio file was not found.");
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
            ct => ExtractAndCacheAsync(key, workspaceKey, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cache.Dispose();
    }

    private async Task<byte[]> ExtractAndCacheAsync(
        PeakCacheKey key,
        string workspaceKey,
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
                    innerCt => _extractor(key.NormalizedPath, key.BucketCount, maxDuration, innerCt),
                    jobCt),
                ct);

        var peaks = await _workspaceGate.RunAsync(workspaceKey, RunOnPeaksLane, flightCt).ConfigureAwait(false);

        if (!flightCt.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _cache.Set(key, peaks, new MemoryCacheEntryOptions
                {
                    SlidingExpiration = _cacheTtl,
                    Size = Math.Max(1, (peaks.Length + 1023) / 1024)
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
