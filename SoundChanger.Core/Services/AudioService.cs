using System.Collections.Concurrent;
using System.Diagnostics;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Enums;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// Thread-safe in-memory audio library scoped to a single workspace.
/// </summary>
public sealed class AudioService : IAudioService, IDisposable
{
    private static readonly StringComparer PathComparer = FileSystemPathComparison.Comparer;
    private static readonly StringComparison PathComparison = FileSystemPathComparison.Comparison;

    private readonly List<AudioFile> _audioFiles = [];
    private readonly HashSet<string> _localReservedPaths = new(PathComparer);
    private readonly Dictionary<string, AudioFile> _convertedMp3Cache = new(PathComparer);
    private readonly ConcurrentDictionary<string, CoalescedOperation<bool>> _inFlightDownloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CoalescedOperation<AudioFile>> _inFlightConversions = new(PathComparer);
    private readonly Lock _sync = new();
    private readonly string _workspaceRootPath;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly IUserWorkspace? _workspace;
    private readonly AudioLimitsOptions _limits;
    private AudioFile _audioFile = new();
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
    /// derived values such as the workspace size in sync.
    /// </summary>
    public event Action? LibraryChanged;

    public string WorkspaceRootPath => _workspaceRootPath;

    public bool Any()
    {
        lock (_sync)
        {
            return _audioFiles.Count > 0;
        }
    }

    public AudioFile GetCurrentFile()
    {
        lock (_sync)
        {
            return _audioFile;
        }
    }

    public AudioFile? TryGetById(int id)
    {
        lock (_sync)
        {
            return _audioFiles.FirstOrDefault(x => x.Id == id);
        }
    }

    public IReadOnlyList<AudioFile> GetList()
    {
        lock (_sync)
        {
            return _audioFiles.ToList();
        }
    }

    public bool CanReturnToPrevious()
    {
        lock (_sync)
        {
            return _audioFiles.IndexOf(_audioFile) > 0;
        }
    }

    public void ReturnTo(int id)
    {
        lock (_sync)
        {
            _audioFile = _audioFiles.FirstOrDefault(x => x.Id == id)
                         ?? throw new KeyNotFoundException($"Audio file with id {id} was not found.");
        }
    }

    public void Delete(int id)
    {
        string? pathToDelete = null;
        string? cachedMp3ToDelete = null;

        lock (_sync)
        {
            var audioToRemove = _audioFiles.FirstOrDefault(x => x.Id == id)
                                ?? throw new KeyNotFoundException($"Audio file with id {id} was not found.");

            var wasCurrent = ReferenceEquals(_audioFile, audioToRemove);

            _audioFiles.Remove(audioToRemove);

            if (!IsPathReferenced(audioToRemove.FilePath))
            {
                pathToDelete = audioToRemove.FilePath;

                if (_convertedMp3Cache.Remove(audioToRemove.FilePath, out var cachedMp3)
                    && !IsPathReferenced(cachedMp3.FilePath))
                {
                    cachedMp3ToDelete = cachedMp3.FilePath;
                }
            }

            if (wasCurrent)
            {
                _audioFile = _audioFiles.LastOrDefault() ?? new AudioFile();
            }
        }

        TryDeleteFile(pathToDelete);
        TryDeleteFile(cachedMp3ToDelete);

        LibraryChanged?.Invoke();
    }

    public double GetAllSize(SizeType type = SizeType.Megabyte)
    {
        lock (_sync)
        {
            return type switch
            {
                SizeType.Byte => _audioFiles.Sum(a => a.Size),
                SizeType.Kilobyte => _audioFiles.Sum(a => a.Size / 1024.0),
                SizeType.Megabyte => _audioFiles.Sum(a => a.Size / 1024.0 / 1024),
                SizeType.Gigabyte => _audioFiles.Sum(a => a.Size / 1024.0 / 1024 / 1024),
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported size type.")
            };
        }
    }

    public void UpdateCurrentToLast()
    {
        lock (_sync)
        {
            if (_audioFiles.Count > 0)
            {
                _audioFile = _audioFiles[^1];
            }
        }
    }

    public void AddAudio(AudioFile audio)
    {
        ArgumentNullException.ThrowIfNull(audio);

        // Compute file metadata before acquiring the lock so disk or FFmpeg probing
        // never blocks concurrent readers or library operations.
        PopulateFileMetadata(audio);

        var added = false;

        lock (_sync)
        {
            var existing = _audioFiles.FirstOrDefault(file =>
                string.Equals(file.FilePath, audio.FilePath, PathComparison));

            if (existing is not null)
            {
                _audioFile = existing;
                return;
            }

            audio.Id = ++_nextId;
            _audioFiles.Add(audio);
            _audioFile = audio;
            added = true;
        }

        if (added)
        {
            LibraryChanged?.Invoke();
        }
    }

    public void ImportFiles(IEnumerable<AudioFile> files, AudioFile? preferredCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(files);

        var importedList = files.Where(f => f is not null).ToList();
        if (importedList.Count == 0)
        {
            return;
        }

        foreach (var file in importedList)
        {
            PopulateFileMetadata(file);
        }

        var changed = false;

        lock (_sync)
        {
            AudioFile? resolvedPreferred = null;

            foreach (var file in importedList)
            {
                var existing = _audioFiles.FirstOrDefault(item =>
                    string.Equals(item.FilePath, file.FilePath, PathComparison));

                if (existing is not null)
                {
                    if (ReferenceEquals(file, preferredCurrent))
                    {
                        resolvedPreferred = existing;
                    }

                    continue;
                }

                file.Id = ++_nextId;
                _audioFiles.Add(file);
                changed = true;

                if (ReferenceEquals(file, preferredCurrent))
                {
                    resolvedPreferred = file;
                }
            }

            if (resolvedPreferred is not null)
            {
                _audioFile = resolvedPreferred;
            }
            else if (!_audioFile.Created && _audioFiles.Count > 0)
            {
                _audioFile = _audioFiles[^1];
            }
        }

        if (changed)
        {
            LibraryChanged?.Invoke();
        }
    }

    public void ReturnToPrevious()
    {
        lock (_sync)
        {
            var index = _audioFiles.IndexOf(_audioFile);

            if (index > 0)
            {
                _audioFile = _audioFiles[index - 1];
            }
        }
    }

    public async Task<bool> LoadAudio(string videoId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        lock (_sync)
        {
            var existing = _audioFiles.FirstOrDefault(f => f.VideoId == videoId && !f.IsChanged);

            if (existing is not null)
            {
                if (File.Exists(existing.FilePath))
                {
                    _audioFile = existing;
                    return true;
                }

                _audioFiles.Remove(existing);
            }
        }

        return await RunCoalescedAsync(
            _inFlightDownloads,
            videoId,
            ct => DownloadAndRegisterAsync(videoId, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public Task ChangeSound(
        AudioFileChangeSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int currentId;
        lock (_sync)
        {
            if (_audioFiles.Count == 0 || !_audioFile.Created)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            currentId = _audioFile.Id;
        }

        return ChangeSound(currentId, settings, cancellationToken);
    }

    public async Task ChangeSound(
        int sourceId,
        AudioFileChangeSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.Normalize();

        AudioFile newAudioFile;
        string sourcePath;
        TimeSpan sourceDuration;
        int sourceSampleRate;
        int sourceChannels;

        lock (_sync)
        {
            if (_audioFiles.Count == 0)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            var source = _audioFiles.FirstOrDefault(x => x.Id == sourceId)
                         ?? throw new KeyNotFoundException($"Audio file with id {sourceId} was not found.");

            sourcePath = source.FilePath;
            sourceDuration = source.Duration;
            sourceSampleRate = source.SampleRate;
            sourceChannels = source.Channels;
            newAudioFile = new AudioFile();
            source.CopyTo(newAudioFile);

            newAudioFile.WWWRootPath = _workspaceRootPath;
            newAudioFile.Extension = settings.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
            newAudioFile.FileName = AudioFileName.ForChange(source.Title, settings);
            ReserveUniqueFileName(newAudioFile);
        }

        try
        {
            // Validate duration and quota before queueing so nobody waits in line just to be rejected.
            var info = await AudioProcessor.EnsureAudioInfoAsync(
                sourcePath,
                sourceDuration,
                sourceSampleRate,
                sourceChannels,
                settings.OutputFormat,
                cancellationToken).ConfigureAwait(false);

            // Tempo stretches the output: 0.1x turns 6 minutes into an hour.
            var outputDuration = info.Duration / settings.Tempo;
            if (outputDuration > _limits.MaxOutputDuration)
            {
                throw AudioLimitExceededException.OutputTooLong(outputDuration, _limits.MaxOutputDuration);
            }

            var estimatedBytes = AudioSizeEstimator.EstimateBytes(
                outputDuration,
                settings.OutputFormat,
                settings.Mp3Bitrate,
                settings.Quality,
                info.SampleRate,
                info.Channels);

            AudioSizeEstimator.EnsureWavSizeAllowed(estimatedBytes, settings.OutputFormat);
            _workspace?.EnsureSpaceAvailable(estimatedBytes);

            await RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace?.EnsureSpaceAvailable(estimatedBytes);
                Directory.CreateDirectory(_workspaceRootPath);

                await AudioProcessor.ProcessAsync(
                    sourcePath,
                    newAudioFile.FilePath,
                    settings,
                    cancellationToken: ct).ConfigureAwait(false);

                EnsureWithinQuotaOrDelete(newAudioFile.FilePath);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            newAudioFile.Created = true;
            newAudioFile.Tempo = settings.Tempo;
            newAudioFile.Pitch = settings.Pitch;
            newAudioFile.Rate = 1;
            newAudioFile.Size = new FileInfo(newAudioFile.FilePath).Length;
            newAudioFile.IsChanged = true;
            await TrySetAudioInfoAsync(newAudioFile, cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                newAudioFile.Id = ++_nextId;
                _audioFiles.Add(newAudioFile);
                _audioFile = newAudioFile;
            }

            ReleaseReservedPath(newAudioFile.FilePath);
            LibraryChanged?.Invoke();
        }
        catch
        {
            ReleaseReservedPath(newAudioFile.FilePath);
            throw;
        }
    }

    public Task<AudioFile> ConvertCurrentToMp3(CancellationToken cancellationToken = default)
    {
        int currentId;
        lock (_sync)
        {
            if (_audioFiles.Count == 0 || !_audioFile.Created)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            currentId = _audioFile.Id;
        }

        return ConvertToMp3(currentId, cancellationToken);
    }

    public async Task<AudioFile> ConvertToMp3(int sourceId, CancellationToken cancellationToken = default)
    {
        AudioFile sourceSnapshot;

        lock (_sync)
        {
            if (_audioFiles.Count == 0)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            var source = _audioFiles.FirstOrDefault(x => x.Id == sourceId)
                         ?? throw new KeyNotFoundException($"Audio file with id {sourceId} was not found.");

            if (source.IsMp3)
            {
                return source;
            }

            if (_convertedMp3Cache.TryGetValue(source.FilePath, out var cached)
                && File.Exists(cached.FilePath))
            {
                return cached;
            }

            sourceSnapshot = new AudioFile();
            source.CopyTo(sourceSnapshot);
        }

        return await RunCoalescedAsync(
            _inFlightConversions,
            sourceSnapshot.FilePath,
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
            return _audioFiles.Any(file =>
                file.VideoId == videoId
                && !file.IsChanged
                && File.Exists(file.FilePath));
        }
    }

    public bool NeedsMp3Conversion(int? sourceId = null)
    {
        lock (_sync)
        {
            if (_audioFiles.Count == 0)
            {
                return false;
            }

            var source = sourceId is > 0
                ? _audioFiles.FirstOrDefault(x => x.Id == sourceId.Value)
                : (_audioFile.Created ? _audioFile : null);

            if (source is null || source.IsMp3)
            {
                return false;
            }

            return !(_convertedMp3Cache.TryGetValue(source.FilePath, out var cached)
                     && File.Exists(cached.FilePath));
        }
    }

    public IReadOnlyCollection<string> GetReferencedPaths()
    {
        lock (_sync)
        {
            var paths = new HashSet<string>(PathComparer);

            foreach (var file in _audioFiles)
            {
                if (!string.IsNullOrWhiteSpace(file.FilePath))
                {
                    paths.Add(Path.GetFullPath(file.FilePath));
                }
            }

            foreach (var cached in _convertedMp3Cache.Values)
            {
                if (!string.IsNullOrWhiteSpace(cached.FilePath))
                {
                    paths.Add(Path.GetFullPath(cached.FilePath));
                }
            }

            return paths;
        }
    }

    public void Dispose()
    {
        // No unmanaged resources held; preserved for interface/lifetime symmetry.
    }

    private async Task<AudioFile> ConvertAndCacheMp3Async(AudioFile sourceSnapshot, CancellationToken cancellationToken)
    {
        var mp3File = new AudioFile();
        sourceSnapshot.CopyTo(mp3File);
        mp3File.WWWRootPath = _workspaceRootPath;
        mp3File.Extension = ".mp3";

        lock (_sync)
        {
            if (_convertedMp3Cache.TryGetValue(sourceSnapshot.FilePath, out var cached)
                && File.Exists(cached.FilePath))
            {
                return cached;
            }

            ReserveUniqueFileName(mp3File);
        }

        try
        {
            var duration = sourceSnapshot.Duration > TimeSpan.Zero
                ? sourceSnapshot.Duration
                : (await AudioProcessor.ProbeAudioInfoOrThrowAsync(sourceSnapshot.FilePath, cancellationToken).ConfigureAwait(false)).Duration;
            var estimatedBytes = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Mp3);

            // Fail fast before waiting in queue, then re-verify once a slot is acquired.
            _workspace?.EnsureSpaceAvailable(estimatedBytes);

            await RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace?.EnsureSpaceAvailable(estimatedBytes);
                Directory.CreateDirectory(_workspaceRootPath);

                await AudioProcessor.ConvertToMp3Async(
                    sourceSnapshot.FilePath,
                    mp3File.FilePath,
                    AudioProcessor.DefaultMp3Bitrate,
                    sourceSnapshot.Channels > 0 ? sourceSnapshot.Channels : null,
                    cancellationToken: ct).ConfigureAwait(false);

                EnsureWithinQuotaOrDelete(mp3File.FilePath);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            mp3File.Created = true;
            mp3File.Size = new FileInfo(mp3File.FilePath).Length;
            await TrySetAudioInfoAsync(mp3File, cancellationToken).ConfigureAwait(false);

            var orphaned = false;

            lock (_sync)
            {
                if (IsPathReferenced(sourceSnapshot.FilePath))
                {
                    _convertedMp3Cache[sourceSnapshot.FilePath] = mp3File;
                }
                else
                {
                    // Source track was deleted while conversion ran; avoid leaking an orphan file.
                    orphaned = true;
                }
            }

            ReleaseReservedPath(mp3File.FilePath);

            if (orphaned)
            {
                TryDeleteFile(mp3File.FilePath);
                throw new InvalidOperationException("The source audio file was removed during conversion.");
            }

            _workspace?.NotifyStorageChanged();
            return mp3File;
        }
        catch
        {
            ReleaseReservedPath(mp3File.FilePath);
            throw;
        }
    }

    private async Task<bool> DownloadAndRegisterAsync(string videoId, CancellationToken cancellationToken)
    {
        // Fail fast before waiting in the download queue using MaxDownloadBytes as the estimate,
        // then re-verify inside the slot and protect the downloaded file from eviction until registered.
        var reserveEstimate = _limits.MaxDownloadBytes;
        _workspace?.EnsureSpaceAvailable(reserveEstimate);

        string? reservedDownloadPath = null;
        try
        {
            var fileInfo = await RunJobAsync<(YoutubeVideo Video, string Path)>(AudioJobKind.Download, async ct =>
            {
                _workspace?.EnsureSpaceAvailable(reserveEstimate);
                Directory.CreateDirectory(_workspaceRootPath);

                var downloaded = await _youtubeDownloader
                    .Download(videoId, _workspaceRootPath, ct)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(downloaded.Path))
                {
                    _workspace?.ReservePaths(downloaded.Path);
                    try
                    {
                        EnsureWithinQuotaOrDelete(downloaded.Path);
                    }
                    catch
                    {
                        ReleaseReservedPath(downloaded.Path);
                        throw;
                    }

                    Volatile.Write(ref reservedDownloadPath, downloaded.Path);
                }

                return downloaded;
            }, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrEmpty(fileInfo.Path))
            {
                return false;
            }

            var audioFile = AudioFile.Init(fileInfo.Path, _workspaceRootPath);
            audioFile.VideoId = videoId;
            audioFile.Author = fileInfo.Video.ChannelTitle?.Replace("- Topic", string.Empty).Trim();
            audioFile.ImageUrl = string.IsNullOrWhiteSpace(fileInfo.Video.ImgUrl)
                ? null
                : fileInfo.Video.ImgUrl;
            audioFile.Title = string.IsNullOrWhiteSpace(fileInfo.Video.Title)
                ? Path.GetFileNameWithoutExtension(fileInfo.Path)
                : fileInfo.Video.Title;
            audioFile.Size = new FileInfo(audioFile.FilePath).Length;
            await TrySetAudioInfoAsync(audioFile, cancellationToken).ConfigureAwait(false);
            audioFile.Created = true;

            lock (_sync)
            {
                var existing = _audioFiles.FirstOrDefault(f => f.VideoId == videoId && !f.IsChanged);
                if (existing is not null && File.Exists(existing.FilePath))
                {
                    _audioFile = existing;
                    return true;
                }

                audioFile.Id = ++_nextId;
                _audioFiles.Add(audioFile);
                _audioFile = audioFile;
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
            TryDeleteFile(path);
            throw;
        }
    }

    private static async Task<T> RunCoalescedAsync<T>(
        ConcurrentDictionary<string, CoalescedOperation<T>> map,
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var operation = map.GetOrAdd(key, _ => new CoalescedOperation<T>(factory));
            if (!operation.TryEnterWaiter())
            {
                map.TryRemove(KeyValuePair.Create(key, operation));
                continue;
            }

            try
            {
                return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (operation.ExitWaiter())
                {
                    map.TryRemove(KeyValuePair.Create(key, operation));
                    operation.CancelIfRunning();
                }
                else if (operation.IsCompleted)
                {
                    map.TryRemove(KeyValuePair.Create(key, operation));
                }
            }
        }
    }

    private sealed class CoalescedOperation<T>
    {
        private readonly Lock _stateLock = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Lazy<Task<T>> _task;
        private int _waiters;
        private bool _closed;
        private bool _ctsDisposed;

        public CoalescedOperation(Func<CancellationToken, Task<T>> factory) =>
            _task = new Lazy<Task<T>>(() =>
            {
                var task = RunAsync(factory);
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return task;
            });

        public bool IsCompleted => _task.IsValueCreated && _task.Value.IsCompleted;

        public bool TryEnterWaiter()
        {
            lock (_stateLock)
            {
                if (_closed)
                {
                    return false;
                }

                _waiters++;
                return true;
            }
        }

        public Task<T> WaitAsync(CancellationToken cancellationToken) =>
            _task.Value.WaitAsync(cancellationToken);

        public bool ExitWaiter()
        {
            lock (_stateLock)
            {
                _waiters--;
                if (_waiters == 0)
                {
                    _closed = true;
                    return true;
                }

                return false;
            }
        }

        public void CancelIfRunning()
        {
            var canCancel = false;
            lock (_stateLock)
            {
                if (!_ctsDisposed && (!_task.IsValueCreated || !_task.Value.IsCompleted))
                {
                    canCancel = true;
                }
            }

            if (canCancel)
            {
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task<T> RunAsync(Func<CancellationToken, Task<T>> factory)
        {
            try
            {
                return await factory(_cts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_stateLock)
                {
                    _ctsDisposed = true;
                    _cts.Dispose();
                }
            }
        }
    }

    private bool IsPathReferenced(string filePath) =>
        _audioFiles.Any(file => string.Equals(file.FilePath, filePath, PathComparison));

    private void ReserveUniqueFileName(AudioFile file)
    {
        if (_workspace is not null)
        {
            file.FileName = _workspace.ReserveUniqueFileName(
                file.FileName,
                IsPathReferenced,
                file.Extension);
            return;
        }

        var baseName = file.FileName;
        var suffix = 1;

        while (File.Exists(file.FilePath)
               || _localReservedPaths.Contains(file.FilePath)
               || IsPathReferenced(file.FilePath))
        {
            suffix++;
            file.FileName = $"{baseName}_{suffix}";
        }

        _localReservedPaths.Add(file.FilePath);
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
        file.WWWRootPath = _workspaceRootPath;
        if (string.IsNullOrEmpty(file.FilePath) || !File.Exists(file.FilePath))
        {
            return;
        }

        if (file.Size <= 0)
        {
            file.Size = new FileInfo(file.FilePath).Length;
        }

        if (file.Duration <= TimeSpan.Zero)
        {
            TrySetAudioInfo(file);
        }
    }

    private static async Task TrySetAudioInfoAsync(AudioFile file, CancellationToken cancellationToken)
    {
        try
        {
            var info = await AudioProcessor.GetAudioInfoAsync(file.FilePath, cancellationToken).ConfigureAwait(false);
            file.Duration = info.Duration;
            file.SampleRate = info.SampleRate;
            file.Channels = info.Channels;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read audio metadata for '{file.FilePath}': {ex.Message}");
        }
    }

    private static void TrySetAudioInfo(AudioFile file)
    {
        try
        {
            var info = AudioProcessor.GetAudioInfo(file.FilePath);
            file.Duration = info.Duration;
            file.SampleRate = info.SampleRate;
            file.Channels = info.Channels;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read audio metadata for '{file.FilePath}': {ex.Message}");
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            // On Windows a streamed or in-use file may be locked briefly; StorageCleanupWorker cleans it later.
            Trace.TraceInformation($"Deferred deletion of locked audio file '{path}': {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Trace.TraceInformation($"Permission denied deleting audio file '{path}': {ex.Message}");
        }
    }
}
