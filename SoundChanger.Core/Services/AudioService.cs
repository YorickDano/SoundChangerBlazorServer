using System.Collections.Concurrent;
using System.Diagnostics;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Enums;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// Thread-safe in-memory audio library. The app is intentionally single-user,
/// so one instance is shared by every circuit.
/// </summary>
public sealed class AudioService : IAudioService, IDisposable
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly List<AudioFile> _audioFiles = [];
    private readonly HashSet<string> _reservedPaths = new(PathComparer);
    private readonly Dictionary<string, AudioFile> _convertedMp3Cache = new(PathComparer);
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _inFlightDownloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<AudioFile>>> _inFlightConversions = new(PathComparer);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AudioStorageOptions _storageOptions;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private AudioFile _audioFile = new();
    private int _nextId;

    public AudioService(
        AudioStorageOptions storageOptions,
        IYoutubeDownloader youtubeDownloader)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
    }

    /// <summary>
    /// Raised after the in-memory library grows or shrinks so layouts can keep
    /// derived values such as the workspace size in sync.
    /// </summary>
    public event Action? LibraryChanged;

    public bool Any()
    {
        _gate.Wait();
        try
        {
            return _audioFiles.Count > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public AudioFile GetCurrentFile()
    {
        _gate.Wait();
        try
        {
            return _audioFile;
        }
        finally
        {
            _gate.Release();
        }
    }

    public AudioFile? TryGetById(int id)
    {
        _gate.Wait();
        try
        {
            return _audioFiles.FirstOrDefault(x => x.Id == id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<AudioFile> GetList()
    {
        _gate.Wait();
        try
        {
            return _audioFiles.ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool CanReturnToPrevious()
    {
        _gate.Wait();
        try
        {
            return _audioFiles.IndexOf(_audioFile) > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void ReturnTo(int id)
    {
        _gate.Wait();
        try
        {
            _audioFile = _audioFiles.FirstOrDefault(x => x.Id == id)
                         ?? throw new KeyNotFoundException($"Audio file with id {id} was not found.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Delete(int id)
    {
        string? pathToDelete = null;
        string? cachedMp3ToDelete = null;

        _gate.Wait();
        try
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
        finally
        {
            _gate.Release();
        }

        TryDeleteFile(pathToDelete);
        TryDeleteFile(cachedMp3ToDelete);

        LibraryChanged?.Invoke();
    }

    public double GetAllSize(SizeType type = SizeType.Megabyte)
    {
        _gate.Wait();
        try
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
        finally
        {
            _gate.Release();
        }
    }

    public void UpdateCurrentToLast()
    {
        _gate.Wait();
        try
        {
            if (_audioFiles.Count > 0)
            {
                _audioFile = _audioFiles[^1];
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void AddAudio(AudioFile audio)
    {
        ArgumentNullException.ThrowIfNull(audio);

        // Compute file metadata before acquiring the lock so disk or FFmpeg probing
        // never blocks concurrent readers or library operations.
        audio.WWWRootPath = _storageOptions.RootPath;
        if (!string.IsNullOrEmpty(audio.FilePath) && File.Exists(audio.FilePath))
        {
            if (audio.Size <= 0)
            {
                audio.Size = new FileInfo(audio.FilePath).Length;
            }

            if (audio.Duration <= TimeSpan.Zero)
            {
                TrySetDuration(audio);
            }
        }

        var added = false;

        _gate.Wait();
        try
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
        finally
        {
            _gate.Release();
        }

        if (added)
        {
            LibraryChanged?.Invoke();
        }
    }

    public void ReturnToPrevious()
    {
        _gate.Wait();
        try
        {
            var index = _audioFiles.IndexOf(_audioFile);

            if (index > 0)
            {
                _audioFile = _audioFiles[index - 1];
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> LoadAudio(string videoId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _audioFiles.FirstOrDefault(f => f.VideoId == videoId);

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
        finally
        {
            _gate.Release();
        }

        var downloadTask = _inFlightDownloads.GetOrAdd(
            videoId,
            id => new Lazy<Task<bool>>(() => DownloadAndRegisterAsync(id)));

        try
        {
            return await downloadTask.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (downloadTask.IsValueCreated && downloadTask.Value.IsCompleted)
            {
                _inFlightDownloads.TryRemove(KeyValuePair.Create(videoId, downloadTask));
            }
        }
    }

    public async Task ChangeSound(
        AudioFileChangeSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.Normalize();

        AudioFile newAudioFile;
        string sourcePath;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_audioFiles.Count == 0)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            sourcePath = _audioFile.FilePath;
            newAudioFile = new AudioFile();
            _audioFile.CopyTo(newAudioFile);

            newAudioFile.Extension = settings.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
            newAudioFile.FileName = AudioFileName.ForChange(_audioFile.Title, settings);
            ReserveUniqueFileName(newAudioFile);
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await AudioProcessor.ProcessAsync(
                sourcePath,
                newAudioFile.FilePath,
                settings,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            newAudioFile.Created = true;
            newAudioFile.Tempo = settings.Tempo;
            newAudioFile.Pitch = settings.Pitch;
            newAudioFile.Rate = 1;
            newAudioFile.Size = new FileInfo(newAudioFile.FilePath).Length;
            newAudioFile.IsChanged = true;
            TrySetDuration(newAudioFile);

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                newAudioFile.Id = ++_nextId;
                _audioFiles.Add(newAudioFile);
                _audioFile = newAudioFile;
            }
            finally
            {
                _reservedPaths.Remove(newAudioFile.FilePath);
                _gate.Release();
            }

            LibraryChanged?.Invoke();
        }
        catch
        {
            await ReleaseReservedPathAsync(newAudioFile.FilePath).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<AudioFile> ConvertCurrentToMp3(CancellationToken cancellationToken = default)
    {
        AudioFile sourceSnapshot;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_audioFiles.Count == 0)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            if (_audioFile.IsMp3)
            {
                return _audioFile;
            }

            if (_convertedMp3Cache.TryGetValue(_audioFile.FilePath, out var cached)
                && File.Exists(cached.FilePath))
            {
                return cached;
            }

            sourceSnapshot = new AudioFile();
            _audioFile.CopyTo(sourceSnapshot);
        }
        finally
        {
            _gate.Release();
        }

        var conversionTask = _inFlightConversions.GetOrAdd(
            sourceSnapshot.FilePath,
            _ => new Lazy<Task<AudioFile>>(() => ConvertAndCacheMp3Async(sourceSnapshot)));

        try
        {
            return await conversionTask.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (conversionTask.IsValueCreated && conversionTask.Value.IsCompleted)
            {
                _inFlightConversions.TryRemove(KeyValuePair.Create(sourceSnapshot.FilePath, conversionTask));
            }
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<AudioFile> ConvertAndCacheMp3Async(AudioFile sourceSnapshot)
    {
        var mp3File = new AudioFile();
        sourceSnapshot.CopyTo(mp3File);
        mp3File.Extension = ".mp3";

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_convertedMp3Cache.TryGetValue(sourceSnapshot.FilePath, out var cached)
                && File.Exists(cached.FilePath))
            {
                return cached;
            }

            ReserveUniqueFileName(mp3File);
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await AudioProcessor.ConvertToMp3Async(sourceSnapshot.FilePath, mp3File.FilePath)
                                .ConfigureAwait(false);

            mp3File.Created = true;
            mp3File.Size = new FileInfo(mp3File.FilePath).Length;
            TrySetDuration(mp3File);

            var orphaned = false;

            await _gate.WaitAsync().ConfigureAwait(false);
            try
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

                _reservedPaths.Remove(mp3File.FilePath);
            }
            finally
            {
                _gate.Release();
            }

            if (orphaned)
            {
                TryDeleteFile(mp3File.FilePath);
                throw new InvalidOperationException("The source audio file was removed during conversion.");
            }

            return mp3File;
        }
        catch
        {
            await ReleaseReservedPathAsync(mp3File.FilePath).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<bool> DownloadAndRegisterAsync(string videoId)
    {
        var fileInfo = await _youtubeDownloader.Download(videoId).ConfigureAwait(false);

        if (string.IsNullOrEmpty(fileInfo.Path))
        {
            return false;
        }

        var audioFile = AudioFile.Init(fileInfo.Path, _storageOptions.RootPath);
        audioFile.VideoId = videoId;
        audioFile.Author = fileInfo.Video.ChannelTitle?.Replace("- Topic", string.Empty).Trim();
        audioFile.ImageUrl = string.IsNullOrWhiteSpace(fileInfo.Video.ImgUrl)
            ? null
            : fileInfo.Video.ImgUrl;
        audioFile.Title = string.IsNullOrWhiteSpace(fileInfo.Video.Title)
            ? Path.GetFileNameWithoutExtension(fileInfo.Path)
            : fileInfo.Video.Title;
        audioFile.Size = new FileInfo(audioFile.FilePath).Length;
        TrySetDuration(audioFile);
        audioFile.Created = true;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var existing = _audioFiles.FirstOrDefault(f => f.VideoId == videoId);
            if (existing is not null && File.Exists(existing.FilePath))
            {
                _audioFile = existing;
                return true;
            }

            audioFile.Id = ++_nextId;
            _audioFiles.Add(audioFile);
            _audioFile = audioFile;
        }
        finally
        {
            _gate.Release();
        }

        LibraryChanged?.Invoke();
        return true;
    }

    private bool IsPathReferenced(string filePath) =>
        _audioFiles.Any(file => string.Equals(file.FilePath, filePath, PathComparison));

    private void ReserveUniqueFileName(AudioFile file)
    {
        var baseName = file.FileName;
        var suffix = 1;

        while (File.Exists(file.FilePath)
               || _reservedPaths.Contains(file.FilePath)
               || IsPathReferenced(file.FilePath))
        {
            suffix++;
            file.FileName = $"{baseName}_{suffix}";
        }

        _reservedPaths.Add(file.FilePath);
    }

    private async Task ReleaseReservedPathAsync(string filePath)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _reservedPaths.Remove(filePath);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void TrySetDuration(AudioFile file)
    {
        try
        {
            file.Duration = AudioProcessor.GetDuration(file.FilePath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read audio duration for '{file.FilePath}': {ex.Message}");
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
            Debug.WriteLine($"Could not delete audio file '{path}': {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"Permission denied deleting audio file '{path}': {ex.Message}");
        }
    }
}
