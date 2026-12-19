using System.Diagnostics;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// Thread-safe in-memory audio library scoped to a single workspace.
/// </summary>
public sealed class AudioService : IAudioService
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;

    private readonly List<AudioFile> _tracks = [];
    private readonly HashSet<string> _localReservedPaths = new(PathComparer);
    private readonly Dictionary<string, AudioFile> _convertedMp3Cache = new(PathComparer);
    private readonly SingleFlightCoordinator<string, bool> _inFlightDownloads = new(StringComparer.Ordinal);
    private readonly SingleFlightCoordinator<string, AudioFile> _inFlightConversions = new(PathComparer);
    private readonly Lock _sync = new();
    private readonly string _workspaceRootPath;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly IUserWorkspace? _workspace;
    private readonly AudioLimitsOptions _limits;
    private AudioFile? _currentTrack;
    private int _nextId;

    public AudioService(
        AudioStorageOptions storageOptions,
        IYoutubeDownloader youtubeDownloader)
        : this(
            (storageOptions ?? throw new ArgumentNullException(nameof(storageOptions))).RootPath,
            youtubeDownloader,
            workspace: null)
    {
    }

    public AudioService(
        string workspaceRootPath,
        IYoutubeDownloader youtubeDownloader,
        IUserWorkspace? workspace = null,
        AudioLimitsOptions? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRootPath);

        _workspaceRootPath = Path.GetFullPath(workspaceRootPath);
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _workspace = workspace;
        _limits = limits ?? workspace?.Limits ?? new AudioLimitsOptions();
    }

    /// <summary>
    /// Raised after the in-memory library grows or shrinks so layouts can keep
    /// derived values such as workspace storage usage in sync.
    /// </summary>
    public event Action? LibraryChanged;

    public string WorkspaceRootPath => _workspaceRootPath;

    public bool HasTracks
    {
        get
        {
            lock (_sync)
            {
                return _tracks.Count > 0;
            }
        }
    }

    public AudioFile? GetCurrentTrack()
    {
        lock (_sync)
        {
            return _currentTrack;
        }
    }

    public AudioFile? TryGetById(int id)
    {
        lock (_sync)
        {
            return _tracks.FirstOrDefault(x => x.Id == id);
        }
    }

    public IReadOnlyList<AudioFile> GetTracks()
    {
        lock (_sync)
        {
            return _tracks.ToList();
        }
    }

    public bool CanSelectPreviousTrack()
    {
        lock (_sync)
        {
            return _currentTrack is not null && _tracks.IndexOf(_currentTrack) > 0;
        }
    }

    public void SelectTrack(int id)
    {
        lock (_sync)
        {
            _currentTrack = _tracks.FirstOrDefault(x => x.Id == id)
                            ?? throw new KeyNotFoundException($"Audio track with id {id} was not found.");
        }
    }

    public void SelectPreviousTrack()
    {
        lock (_sync)
        {
            if (_currentTrack is null)
            {
                return;
            }

            var currentIndex = _tracks.IndexOf(_currentTrack);
            if (currentIndex > 0)
            {
                _currentTrack = _tracks[currentIndex - 1];
            }
        }
    }

    public void DeleteTrack(int id)
    {
        string? pathToDelete = null;
        string? cachedMp3ToDelete = null;

        lock (_sync)
        {
            var trackToRemove = _tracks.FirstOrDefault(x => x.Id == id)
                                ?? throw new KeyNotFoundException($"Audio track with id {id} was not found.");

            var wasCurrent = ReferenceEquals(_currentTrack, trackToRemove);

            _tracks.Remove(trackToRemove);

            if (!IsPathReferenced(trackToRemove.FullPath))
            {
                pathToDelete = trackToRemove.FullPath;

                if (_convertedMp3Cache.Remove(trackToRemove.FullPath, out var cachedMp3)
                    && !IsPathReferenced(cachedMp3.FullPath))
                {
                    cachedMp3ToDelete = cachedMp3.FullPath;
                }
            }

            if (wasCurrent)
            {
                _currentTrack = _tracks.LastOrDefault();
            }
        }

        StorageFileHelper.TryDeleteFile(pathToDelete);
        StorageFileHelper.TryDeleteFile(cachedMp3ToDelete);

        LibraryChanged?.Invoke();
    }

    public long GetTotalSizeBytes()
    {
        lock (_sync)
        {
            return _tracks.Sum(track => track.SizeBytes);
        }
    }

    public AudioFile AddTrack(AudioFile track)
    {
        ArgumentNullException.ThrowIfNull(track);

        // Compute file metadata before acquiring the lock so disk or FFmpeg probing
        // never blocks concurrent readers or library operations.
        PopulateFileMetadata(track);

        var added = false;
        AudioFile result;

        lock (_sync)
        {
            var existing = _tracks.FirstOrDefault(file =>
                string.Equals(file.FullPath, track.FullPath, PathComparison));

            if (existing is not null)
            {
                _currentTrack = existing;
                return existing;
            }

            track.Id = ++_nextId;
            _tracks.Add(track);
            _currentTrack = track;
            result = track;
            added = true;
        }

        if (added)
        {
            LibraryChanged?.Invoke();
        }

        return result;
    }

    public void ImportTracks(IEnumerable<AudioFile> tracks, AudioFile? preferredCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);

        var importedList = tracks.Where(track => track is not null).ToList();
        if (importedList.Count == 0)
        {
            return;
        }

        foreach (var track in importedList)
        {
            PopulateFileMetadata(track);
        }

        var changed = false;

        lock (_sync)
        {
            AudioFile? resolvedPreferred = null;

            foreach (var track in importedList)
            {
                var existing = _tracks.FirstOrDefault(item =>
                    string.Equals(item.FullPath, track.FullPath, PathComparison));

                if (existing is not null)
                {
                    if (ReferenceEquals(track, preferredCurrent))
                    {
                        resolvedPreferred = existing;
                    }

                    continue;
                }

                track.Id = ++_nextId;
                _tracks.Add(track);
                changed = true;

                if (ReferenceEquals(track, preferredCurrent))
                {
                    resolvedPreferred = track;
                }
            }

            if (resolvedPreferred is not null)
            {
                _currentTrack = resolvedPreferred;
            }
            else if (_currentTrack is null && _tracks.Count > 0)
            {
                _currentTrack = _tracks[^1];
            }
        }

        if (changed)
        {
            LibraryChanged?.Invoke();
        }
    }

    public async Task<bool> LoadYoutubeVideoAsync(string videoId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        lock (_sync)
        {
            var existing = _tracks.FirstOrDefault(f => f.VideoId == videoId && !f.IsProcessed);

            if (existing is not null)
            {
                if (File.Exists(existing.FullPath))
                {
                    _currentTrack = existing;
                    return true;
                }

                _tracks.Remove(existing);
            }
        }

        return await _inFlightDownloads.RunAsync(
            videoId,
            ct => DownloadAndRegisterAsync(videoId, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ApplyEffectsAsync(
        int sourceId,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = settings.Normalized();

        string sourcePath;
        bool sourceIsProcessed;
        AudioMediaInfo cachedSourceInfo;
        AudioFile outputTrack;

        lock (_sync)
        {
            if (_tracks.Count == 0)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            var source = _tracks.FirstOrDefault(x => x.Id == sourceId)
                         ?? throw new KeyNotFoundException($"Audio track with id {sourceId} was not found.");

            sourcePath = source.FullPath;
            sourceIsProcessed = source.IsProcessed;
            cachedSourceInfo = new AudioMediaInfo(source.Duration, source.SampleRateHz, source.Channels);
            outputTrack = source.Clone();

            outputTrack.DirectoryPath = _workspaceRootPath;
            outputTrack.Extension = snapshot.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
            outputTrack.FileNameWithoutExtension = AudioFileName.ForEffects(source.Title, snapshot);
            ReserveUniqueFileName(outputTrack);
        }

        try
        {
            // Validate duration and quota before queueing so nobody waits in line just to be rejected.
            var info = await MediaProbe.GetOrProbeAsync(
                sourcePath,
                cachedSourceInfo,
                snapshot.OutputFormat,
                cancellationToken).ConfigureAwait(false);

            // Tempo stretches the output: 0.1x turns 6 minutes into an hour.
            var outputDuration = info.Duration / snapshot.Tempo;
            if (outputDuration > _limits.MaxOutputDuration)
            {
                throw AudioLimitExceededException.OutputTooLong(outputDuration, _limits.MaxOutputDuration);
            }

            var estimatedBytes = AudioSizeEstimator.EstimateBytes(
                outputDuration,
                snapshot.OutputFormat,
                snapshot.Mp3BitrateKbps,
                snapshot.Quality,
                info.SampleRateHz,
                info.Channels);

            AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, snapshot.OutputFormat);
            _workspace?.EnsureSpaceAvailable(estimatedBytes);

            // Processed tracks (e.g. a 30-min source slowed to 0.5x = 60 min) are legitimately
            // allowed up to MaxOutputDuration when re-edited.
            var maxInputDuration = sourceIsProcessed
                ? TimeSpan.FromTicks(Math.Max(_limits.MaxTrackDuration.Ticks, _limits.MaxOutputDuration.Ticks))
                : _limits.MaxTrackDuration;
            var processingOptions = new AudioProcessingOptions(
                MaxInputDuration: maxInputDuration,
                MaxOutputDuration: _limits.MaxOutputDuration,
                MaxOutputBytes: _workspace?.QuotaBytes,
                KnownSourceInfo: info);

            var renderedInfo = await RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace?.EnsureSpaceAvailable(estimatedBytes);
                Directory.CreateDirectory(_workspaceRootPath);

                var rendered = await AudioProcessor.ApplyEffectsAsync(
                    sourcePath,
                    outputTrack.FullPath,
                    snapshot,
                    processingOptions,
                    cancellationToken: ct).ConfigureAwait(false);

                EnsureWithinQuotaOrDelete(outputTrack.FullPath);
                return rendered;
            }, cancellationToken).ConfigureAwait(false);

            outputTrack.Tempo = snapshot.Tempo;
            outputTrack.Pitch = snapshot.Pitch;
            outputTrack.SizeBytes = new FileInfo(outputTrack.FullPath).Length;
            outputTrack.IsProcessed = true;
            outputTrack.Duration = renderedInfo.Duration;
            outputTrack.SampleRateHz = renderedInfo.SampleRateHz;
            outputTrack.Channels = renderedInfo.Channels;

            lock (_sync)
            {
                outputTrack.Id = ++_nextId;
                _tracks.Add(outputTrack);
                _currentTrack = outputTrack;
            }

            ReleaseReservedPath(outputTrack.FullPath);
            LibraryChanged?.Invoke();
        }
        catch
        {
            ReleaseReservedPath(outputTrack.FullPath);
            throw;
        }
    }

    public Task<AudioFile> ConvertCurrentToMp3Async(CancellationToken cancellationToken = default)
    {
        int currentId;
        lock (_sync)
        {
            if (_tracks.Count == 0 || _currentTrack is null)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            currentId = _currentTrack.Id;
        }

        return ConvertToMp3Async(currentId, cancellationToken);
    }

    public async Task<AudioFile> ConvertToMp3Async(int sourceId, CancellationToken cancellationToken = default)
    {
        AudioFile sourceSnapshot;

        lock (_sync)
        {
            if (_tracks.Count == 0)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            var source = _tracks.FirstOrDefault(x => x.Id == sourceId)
                         ?? throw new KeyNotFoundException($"Audio track with id {sourceId} was not found.");

            if (source.IsMp3)
            {
                return source;
            }

            if (_convertedMp3Cache.TryGetValue(source.FullPath, out var cached)
                && File.Exists(cached.FullPath))
            {
                return cached;
            }

            sourceSnapshot = source.Clone();
        }

        return await _inFlightConversions.RunAsync(
            sourceSnapshot.FullPath,
            ct => ConvertAndCacheMp3Async(sourceSnapshot, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public bool HasLoadedVideo(string videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return false;
        }

        lock (_sync)
        {
            return _tracks.Any(file =>
                file.VideoId == videoId
                && !file.IsProcessed
                && File.Exists(file.FullPath));
        }
    }

    public bool NeedsMp3Conversion(int? sourceId = null)
    {
        lock (_sync)
        {
            if (_tracks.Count == 0)
            {
                return false;
            }

            var source = sourceId is > 0
                ? _tracks.FirstOrDefault(x => x.Id == sourceId.Value)
                : _currentTrack;

            if (source is null || source.IsMp3)
            {
                return false;
            }

            return !(_convertedMp3Cache.TryGetValue(source.FullPath, out var cached)
                     && File.Exists(cached.FullPath));
        }
    }

    public IReadOnlySet<string> GetReferencedPaths()
    {
        lock (_sync)
        {
            var paths = new HashSet<string>(PathComparer);

            foreach (var file in _tracks)
            {
                if (!string.IsNullOrWhiteSpace(file.FullPath))
                {
                    paths.Add(Path.GetFullPath(file.FullPath));
                }
            }

            foreach (var cached in _convertedMp3Cache.Values)
            {
                if (!string.IsNullOrWhiteSpace(cached.FullPath))
                {
                    paths.Add(Path.GetFullPath(cached.FullPath));
                }
            }

            return paths;
        }
    }

    private async Task<AudioFile> ConvertAndCacheMp3Async(AudioFile sourceSnapshot, CancellationToken cancellationToken)
    {
        var mp3Track = sourceSnapshot.Clone();
        mp3Track.DirectoryPath = _workspaceRootPath;
        mp3Track.Extension = ".mp3";

        lock (_sync)
        {
            if (_convertedMp3Cache.TryGetValue(sourceSnapshot.FullPath, out var cached)
                && File.Exists(cached.FullPath))
            {
                return cached;
            }

            ReserveUniqueFileName(mp3Track);
        }

        try
        {
            var sourceInfo = sourceSnapshot.Duration > TimeSpan.Zero
                ? new AudioMediaInfo(sourceSnapshot.Duration, sourceSnapshot.SampleRateHz, sourceSnapshot.Channels)
                : await MediaProbe.ProbeOrThrowAsync(sourceSnapshot.FullPath, cancellationToken).ConfigureAwait(false);
            var estimatedBytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);

            // Fail fast before waiting in queue, then re-verify once a slot is acquired.
            _workspace?.EnsureSpaceAvailable(estimatedBytes);

            var targetChannels = FfmpegProcessHelper.ClampInternalChannels(sourceInfo.Channels);
            var targetSampleRate = FfmpegProcessHelper.ClampInternalSampleRate(sourceInfo.SampleRateHz);
            var conversionOptions = new AudioProcessingOptions(
                MaxOutputDuration: _limits.MaxOutputDuration,
                MaxOutputBytes: _workspace?.QuotaBytes,
                KnownSourceInfo: sourceInfo);

            await RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace?.EnsureSpaceAvailable(estimatedBytes);
                Directory.CreateDirectory(_workspaceRootPath);

                await AudioProcessor.ConvertToMp3Async(
                    sourceSnapshot.FullPath,
                    mp3Track.FullPath,
                    AudioProcessor.DefaultMp3BitrateKbps,
                    targetChannels,
                    conversionOptions,
                    cancellationToken: ct).ConfigureAwait(false);

                EnsureWithinQuotaOrDelete(mp3Track.FullPath);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            mp3Track.SizeBytes = new FileInfo(mp3Track.FullPath).Length;
            mp3Track.Duration = sourceInfo.Duration;
            mp3Track.SampleRateHz = targetSampleRate ?? sourceInfo.SampleRateHz;
            mp3Track.Channels = targetChannels;

            var orphaned = false;

            lock (_sync)
            {
                if (IsPathReferenced(sourceSnapshot.FullPath))
                {
                    _convertedMp3Cache[sourceSnapshot.FullPath] = mp3Track;
                }
                else
                {
                    // Source track was deleted while conversion ran; avoid leaking an orphan file.
                    orphaned = true;
                }
            }

            ReleaseReservedPath(mp3Track.FullPath);

            if (orphaned)
            {
                StorageFileHelper.TryDeleteFile(mp3Track.FullPath);
                throw new InvalidOperationException("The source audio file was removed during conversion.");
            }

            _workspace?.NotifyStorageChanged();
            return mp3Track;
        }
        catch
        {
            ReleaseReservedPath(mp3Track.FullPath);
            throw;
        }
    }

    private async Task<bool> DownloadAndRegisterAsync(string videoId, CancellationToken cancellationToken)
    {
        // Fail fast before waiting in the download queue using MaxDownloadBytes as the estimate,
        // then reserve space + staging prefix inside the slot so concurrent cleanup cannot evict
        // intermediate yt-dlp files and partial artifacts are always cleaned up in finally.
        var reserveEstimate = _limits.MaxDownloadBytes;
        _workspace?.EnsureSpaceAvailable(reserveEstimate);

        string? reservedDownloadPath = null;
        try
        {
            var downloaded = await RunJobAsync<(YoutubeVideo Video, string FilePath)>(AudioJobKind.Download, async ct =>
            {
                using var spaceReservation = _workspace?.ReserveSpace(reserveEstimate);
                Directory.CreateDirectory(_workspaceRootPath);

                var stagingDir = Path.Combine(_workspaceRootPath, ".dl", Guid.NewGuid().ToString("N"));
                _workspace?.ReservePaths(stagingDir);

                try
                {
                    Directory.CreateDirectory(stagingDir);

                    var result = await _youtubeDownloader
                        .DownloadAudioAsync(videoId, stagingDir, ct)
                        .ConfigureAwait(false);

                    if (string.IsNullOrEmpty(result.FilePath))
                    {
                        return result;
                    }

                    var finalPath = MoveDownloadedFileToRoot(result.FilePath, stagingDir);
                    Volatile.Write(ref reservedDownloadPath, finalPath);

                    // Clean up staging remnants and release the upfront byte estimate before
                    // verifying actual on-disk usage against the workspace quota.
                    TryDeleteDirectory(stagingDir);
                    spaceReservation?.Dispose();

                    try
                    {
                        EnsureWithinQuotaOrDelete(finalPath);
                    }
                    catch
                    {
                        var failedPath = Interlocked.Exchange(ref reservedDownloadPath, null);
                        if (!string.IsNullOrEmpty(failedPath))
                        {
                            ReleaseReservedPath(failedPath);
                        }

                        throw;
                    }

                    return (result.Video, finalPath);
                }
                finally
                {
                    TryDeleteDirectory(stagingDir);
                    _workspace?.ReleaseReservedPaths(stagingDir);
                }
            }, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrEmpty(downloaded.FilePath))
            {
                return false;
            }

            var audioFile = AudioFile.FromFilePath(downloaded.FilePath, _workspaceRootPath);
            audioFile.VideoId = videoId;
            audioFile.Author = downloaded.Video.ChannelTitle?.Replace("- Topic", string.Empty).Trim();
            audioFile.ThumbnailUrl = string.IsNullOrWhiteSpace(downloaded.Video.ThumbnailUrl)
                ? null
                : downloaded.Video.ThumbnailUrl;
            audioFile.Title = string.IsNullOrWhiteSpace(downloaded.Video.Title)
                ? Path.GetFileNameWithoutExtension(downloaded.FilePath)
                : downloaded.Video.Title;
            audioFile.SizeBytes = new FileInfo(audioFile.FullPath).Length;
            await TrySetAudioInfoAsync(audioFile, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                var existing = _tracks.FirstOrDefault(f => f.VideoId == videoId && !f.IsProcessed);
                if (existing is not null && File.Exists(existing.FullPath))
                {
                    _currentTrack = existing;
                    return true;
                }

                audioFile.Id = ++_nextId;
                _tracks.Add(audioFile);
                _currentTrack = audioFile;
            }

            LibraryChanged?.Invoke();
            return true;
        }
        finally
        {
            var pathToRelease = Interlocked.Exchange(ref reservedDownloadPath, null);
            if (!string.IsNullOrEmpty(pathToRelease))
            {
                ReleaseReservedPath(pathToRelease);
            }
        }
    }

    private string MoveDownloadedFileToRoot(string downloadedFilePath, string stagingDir)
    {
        var fullDownloadedPath = Path.GetFullPath(downloadedFilePath);
        if (!WorkspacePathGuard.IsWithinRoot(stagingDir, fullDownloadedPath))
        {
            // Already outside the staging folder (e.g., pre-populated test double path).
            _workspace?.ReservePaths(fullDownloadedPath);
            return fullDownloadedPath;
        }

        var baseName = Path.GetFileNameWithoutExtension(fullDownloadedPath);
        var extension = Path.GetExtension(fullDownloadedPath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "download";
        }

        var candidate = new AudioFile
        {
            DirectoryPath = _workspaceRootPath,
            FileNameWithoutExtension = baseName,
            Extension = extension
        };

        lock (_sync)
        {
            ReserveUniqueFileName(candidate);
        }

        var destinationPath = candidate.FullPath;

        try
        {
            File.Move(fullDownloadedPath, destinationPath);
            return destinationPath;
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(destinationPath);
            ReleaseReservedPath(destinationPath);
            throw;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken) =>
        _workspace is not null
            ? _workspace.RunJobAsync(kind, job, cancellationToken)
            : AsyncTimeout.RunJobAsync(kind, _limits, job, cancellationToken);

    /// <summary>
    /// Verifies the workspace is still within its quota after a write; removes
    /// the new file and rethrows when it is not.
    /// </summary>
    private void EnsureWithinQuotaOrDelete(string path)
    {
        if (_workspace is null)
        {
            return;
        }

        try
        {
            _workspace.VerifyWithinQuota();
        }
        catch (AudioLimitExceededException)
        {
            StorageFileHelper.TryDeleteFile(path);
            throw;
        }
    }

    private bool IsPathReferenced(string filePath) =>
        _tracks.Any(file => string.Equals(file.FullPath, filePath, PathComparison));

    private void ReserveUniqueFileName(AudioFile file)
    {
        if (_workspace is not null)
        {
            file.FileNameWithoutExtension = _workspace.ReserveUniqueFileName(
                file.FileNameWithoutExtension,
                IsPathReferenced,
                file.Extension);
            return;
        }

        var baseName = file.FileNameWithoutExtension;
        var suffix = 1;

        while (File.Exists(file.FullPath)
               || _localReservedPaths.Contains(file.FullPath)
               || IsPathReferenced(file.FullPath))
        {
            suffix++;
            file.FileNameWithoutExtension = $"{baseName}_{suffix}";
        }

        _localReservedPaths.Add(file.FullPath);
    }

    private void ReleaseReservedPath(string filePath)
    {
        if (_workspace is not null)
        {
            _workspace.ReleaseReservedPaths(filePath);
            return;
        }

        lock (_sync)
        {
            _localReservedPaths.Remove(filePath);
        }
    }

    private void PopulateFileMetadata(AudioFile file)
    {
        if (file.Duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(file), "Track duration cannot be negative.");
        }

        file.DirectoryPath = _workspaceRootPath;
        if (string.IsNullOrEmpty(file.FullPath) || !File.Exists(file.FullPath))
        {
            return;
        }

        if (file.SizeBytes <= 0)
        {
            file.SizeBytes = new FileInfo(file.FullPath).Length;
        }
    }

    private static async Task TrySetAudioInfoAsync(AudioFile file, CancellationToken cancellationToken)
    {
        try
        {
            var info = await MediaProbe.ProbeAsync(file.FullPath, cancellationToken).ConfigureAwait(false);
            if (info is { Duration.Ticks: > 0 } resolved)
            {
                file.Duration = resolved.Duration;
                file.SampleRateHz = resolved.SampleRateHz;
                file.Channels = resolved.Channels;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read audio metadata for '{file.FullPath}': {ex.Message}");
        }
    }
}
