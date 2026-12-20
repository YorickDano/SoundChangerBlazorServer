using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// Thread-safe audio operations backed by a workspace's unified <see cref="AudioLibrary"/>
/// and <see cref="IUserWorkspace.RenderNewFileAsync"/> write pipeline.
/// </summary>
public sealed class AudioService : IAudioService
{
    private readonly string _workspaceRootPath;
    private readonly AudioLibrary _library;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly IUserWorkspace _workspace;

    internal AudioService(
        string workspaceRootPath,
        AudioLibrary library,
        IYoutubeDownloader youtubeDownloader,
        IUserWorkspace workspace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRootPath);

        _workspaceRootPath = Path.GetFullPath(workspaceRootPath);
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public event Action? LibraryChanged
    {
        add => _library.Changed += value;
        remove => _library.Changed -= value;
    }

    public bool HasTracks => _library.HasTracks;

    public AudioFile? TryGetById(int id) => _library.TryGetById(id);

    public IReadOnlyList<AudioFile> GetTracks() => _library.GetTracks();

    public IReadOnlyList<AudioFile> GetTracks(AudioFileKind kind) => _library.GetTracks(kind);

    public void DeleteTrack(int id)
    {
        _ = _library.Remove(
            id,
            canRemove: track => string.IsNullOrWhiteSpace(track.FullPath)
                                || !_workspace.IsPathReserved(track.FullPath),
            beforeNotify: DeleteFiles);
    }

    public AudioFile AddTrack(AudioFile track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return _library.Add(NormalizeForWorkspace(track));
    }

    public IReadOnlyList<AudioFile> ImportTracks(IEnumerable<AudioFile> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);

        var normalized = tracks
            .Where(static t => t is not null)
            .Select(NormalizeForWorkspace)
            .ToList();

        return _library.ImportRange(normalized);
    }

    public async Task<AudioFile?> LoadYoutubeVideoAsync(string videoId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var existing = _library.FindOriginalByVideoId(videoId);
        if (existing is not null)
        {
            if (File.Exists(existing.FullPath))
            {
                return existing;
            }

            _library.RemoveStale(existing.Id, beforeNotify: DeleteFiles);
        }

        return await DownloadAndRegisterAsync(videoId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AudioFile> ApplyEffectsAsync(
        int sourceId,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = settings.Normalized();
        var source = GetRequiredSource(sourceId);

        using var inputGuard = _workspace.ReserveWrite(0, source.FullPath);

        var info = await MediaProbe.GetOrProbeAsync(
            source.FullPath,
            source.MediaInfo,
            snapshot.OutputFormat,
            cancellationToken).ConfigureAwait(false);

        var limits = _workspace.Limits;
        var outputDuration = info.Duration / snapshot.Tempo;
        if (outputDuration > limits.MaxOutputDuration)
        {
            throw UserFacingException.OutputTooLong(outputDuration, limits.MaxOutputDuration);
        }

        var estimatedBytes = AudioSizeEstimator.EstimateBytes(
            outputDuration,
            snapshot.OutputFormat,
            snapshot.Mp3BitrateKbps,
            snapshot.Quality,
            info.SampleRateHz,
            info.Channels);

        AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, snapshot.OutputFormat);

        var processingOptions = BuildProcessingOptions(source.IsProcessed, info);
        var target = source with
        {
            Id = 0,
            DirectoryPath = _workspaceRootPath,
            Extension = snapshot.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav",
            FileNameWithoutExtension = AudioFileName.ForEffects(source.Title, snapshot),
            Kind = AudioFileKind.Effect,
            ParentId = source.Id,
            Tempo = snapshot.Tempo,
            Pitch = snapshot.Pitch
        };

        return await _workspace.RenderNewFileAsync(
            target,
            estimatedBytes,
            AudioJobKind.Processing,
            async (outputPath, ct) => await AudioProcessor.ApplyEffectsAsync(
                source.FullPath,
                outputPath,
                snapshot,
                processingOptions,
                ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<AudioFile> CutAsync(
        int sourceId,
        AudioCutSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = settings.Normalized();
        if (!double.IsFinite(snapshot.StartSeconds)
            || !double.IsFinite(snapshot.EndSeconds)
            || snapshot.StartSeconds < 0
            || snapshot.EndSeconds <= snapshot.StartSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "The cut range is invalid.");
        }

        var source = GetRequiredSource(sourceId);

        using var inputGuard = _workspace.ReserveWrite(0, source.FullPath);

        var info = await MediaProbe.GetOrProbeAsync(
            source.FullPath,
            source.MediaInfo,
            snapshot.OutputFormat,
            cancellationToken).ConfigureAwait(false);

        var expectedDuration = EstimateCutDuration(info.Duration, snapshot);
        var estimatedBytes = AudioSizeEstimator.EstimateBytes(
            expectedDuration,
            snapshot.OutputFormat,
            snapshot.Mp3BitrateKbps,
            sampleRateHz: info.SampleRateHz,
            channels: info.Channels);

        AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, snapshot.OutputFormat);

        var modeLabel = snapshot.Mode == AudioCutMode.RemoveSelection ? "Cut Out" : "Trimmed";
        var cutOptions = BuildProcessingOptions(source.IsProcessed, info);
        var target = source with
        {
            Id = 0,
            Title = $"{source.Title} ({modeLabel})",
            DirectoryPath = _workspaceRootPath,
            Extension = snapshot.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav",
            FileNameWithoutExtension = AudioFileName.ForCut(source.Title, snapshot),
            Kind = AudioFileKind.Cut,
            ParentId = source.Id
        };

        return await _workspace.RenderNewFileAsync(
            target,
            estimatedBytes,
            AudioJobKind.Processing,
            async (outputPath, ct) => await AudioProcessor.CutAsync(
                source.FullPath,
                outputPath,
                snapshot,
                cutOptions,
                ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<AudioFile> ConvertToMp3Async(int sourceId, CancellationToken cancellationToken = default)
    {
        var source = GetRequiredSource(sourceId);
        if (source.IsMp3)
        {
            return source;
        }

        var cached = _library.FindConvertedFor(source.Id);
        if (cached is not null)
        {
            if (File.Exists(cached.FullPath))
            {
                return cached;
            }

            _library.RemoveStale(cached.Id);
        }

        using var inputGuard = _workspace.ReserveWrite(0, source.FullPath);

        var sourceInfo = source.Duration > TimeSpan.Zero
            ? source.MediaInfo
            : await MediaProbe.ProbeOrThrowAsync(source.FullPath, cancellationToken).ConfigureAwait(false);
        var estimatedBytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);

        var targetChannels = FfmpegProcessHelper.ClampInternalChannels(sourceInfo.Channels);
        var targetSampleRate = FfmpegProcessHelper.ClampInternalSampleRate(sourceInfo.SampleRateHz);
        var conversionOptions = new AudioProcessingOptions(
            MaxOutputDuration: _workspace.Limits.MaxOutputDuration,
            MaxOutputBytes: _workspace.QuotaBytes,
            KnownSourceInfo: sourceInfo);

        var target = source with
        {
            Id = 0,
            DirectoryPath = _workspaceRootPath,
            Extension = ".mp3",
            Kind = AudioFileKind.Converted,
            ParentId = source.Id,
            Duration = sourceInfo.Duration,
            SampleRateHz = targetSampleRate ?? sourceInfo.SampleRateHz,
            Channels = targetChannels
        };

        var resultInfo = new AudioMediaInfo(
            sourceInfo.Duration,
            targetSampleRate ?? sourceInfo.SampleRateHz,
            targetChannels);

        return await _workspace.RenderNewFileAsync(
            target,
            estimatedBytes,
            AudioJobKind.Processing,
            async (outputPath, ct) =>
            {
                await AudioProcessor.ConvertToMp3Async(
                    source.FullPath,
                    outputPath,
                    AudioRanges.DefaultMp3BitrateKbps,
                    targetChannels,
                    conversionOptions,
                    ct).ConfigureAwait(false);
                return resultInfo;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public bool HasLoadedVideo(string videoId)
    {
        var existing = _library.FindOriginalByVideoId(videoId);
        return existing is not null && File.Exists(existing.FullPath);
    }

    public bool NeedsMp3Conversion(int sourceId)
    {
        var source = _library.TryGetById(sourceId);
        if (source is null || source.IsMp3)
        {
            return false;
        }

        var cached = _library.FindConvertedFor(source.Id);
        return cached is null || !File.Exists(cached.FullPath);
    }

    public IReadOnlySet<string> GetReferencedPaths() => _library.GetReferencedPaths();

    private AudioFile GetRequiredSource(int sourceId)
    {
        if (!_library.HasTracks)
        {
            throw new InvalidOperationException("No audio file is loaded.");
        }

        return _library.TryGetById(sourceId)
               ?? throw new KeyNotFoundException($"Audio track with id {sourceId} was not found.");
    }

    private AudioProcessingOptions BuildProcessingOptions(bool sourceIsProcessed, AudioMediaInfo knownSourceInfo)
    {
        var limits = _workspace.Limits;
        // Processed tracks (e.g. a 30-min source slowed to 0.5x = 60 min) are legitimately
        // allowed up to MaxOutputDuration when re-edited or cut.
        var maxInputDuration = sourceIsProcessed
            ? TimeSpan.FromTicks(Math.Max(limits.MaxTrackDuration.Ticks, limits.MaxOutputDuration.Ticks))
            : limits.MaxTrackDuration;

        return new AudioProcessingOptions(
            MaxInputDuration: maxInputDuration,
            MaxOutputDuration: limits.MaxOutputDuration,
            MaxOutputBytes: _workspace.QuotaBytes,
            KnownSourceInfo: knownSourceInfo);
    }

    private static TimeSpan EstimateCutDuration(TimeSpan sourceDuration, AudioCutSettings settings)
    {
        var totalSeconds = Math.Max(0, sourceDuration.TotalSeconds);
        var start = Math.Clamp(settings.StartSeconds, 0, totalSeconds);
        var end = Math.Clamp(settings.EndSeconds, start, totalSeconds);
        var selection = Math.Max(0, end - start);

        var expectedSeconds = settings.Mode == AudioCutMode.RemoveSelection
            ? Math.Max(0, totalSeconds - selection)
            : selection;
        return TimeSpan.FromSeconds(expectedSeconds);
    }

    private async Task<AudioFile?> DownloadAndRegisterAsync(string videoId, CancellationToken cancellationToken)
    {
        var reserveEstimate = _workspace.Limits.MaxDownloadBytes;
        _workspace.EnsureSpaceAvailable(reserveEstimate);

        WriteReservation? finalPathReservation = null;
        string? finalFilePath = null;

        try
        {
            var downloaded = await _workspace.RunJobAsync<(YoutubeVideo Video, string FilePath)>(AudioJobKind.Download, async ct =>
            {
                var stagingDir = Path.Combine(_workspaceRootPath, ".dl", Guid.NewGuid().ToString("N"));
                using var stagingReservation = _workspace.ReserveWrite(reserveEstimate, stagingDir);
                Directory.CreateDirectory(stagingDir);

                try
                {
                    var result = await _youtubeDownloader
                        .DownloadAudioAsync(videoId, stagingDir, ct)
                        .ConfigureAwait(false);

                    if (string.IsNullOrEmpty(result.FilePath))
                    {
                        return result;
                    }

                    var (movedPath, movedReservation) = MoveDownloadedFileToRoot(result.FilePath, stagingDir);
                    finalPathReservation = movedReservation;
                    finalFilePath = movedPath;

                    // Clean up staging remnants and release the upfront byte estimate before
                    // verifying actual on-disk usage against the workspace quota.
                    StorageFileHelper.TryDeleteDirectory(stagingDir);
                    stagingReservation.ReleaseBytes();

                    try
                    {
                        _workspace.VerifyWithinQuota();
                    }
                    catch (UserFacingException)
                    {
                        if (StorageFileHelper.TryDeleteFile(movedPath))
                        {
                            _workspace.NotifyStorageChanged();
                        }

                        throw;
                    }

                    return (result.Video, movedPath);
                }
                finally
                {
                    StorageFileHelper.TryDeleteDirectory(stagingDir);
                }
            }, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrEmpty(downloaded.FilePath))
            {
                return null;
            }

            // Post-job probe and registration use CancellationToken.None (CORE-13).
            var probed = await MediaProbe.ProbeAsync(downloaded.FilePath, CancellationToken.None)
                .ConfigureAwait(false);
            var baseFile = AudioFile.FromFilePath(downloaded.FilePath, _workspaceRootPath);
            var candidate = baseFile with
            {
                VideoId = videoId,
                Kind = AudioFileKind.Original,
                Author = downloaded.Video.ChannelTitle?.Replace("- Topic", string.Empty).Trim(),
                ThumbnailUrl = string.IsNullOrWhiteSpace(downloaded.Video.ThumbnailUrl)
                    ? null
                    : downloaded.Video.ThumbnailUrl,
                Title = string.IsNullOrWhiteSpace(downloaded.Video.Title)
                    ? Path.GetFileNameWithoutExtension(downloaded.FilePath)
                    : downloaded.Video.Title,
                SizeBytes = new FileInfo(downloaded.FilePath).Length,
                Duration = probed?.Duration is { Ticks: > 0 } d ? d : TimeSpan.Zero,
                SampleRateHz = probed?.SampleRateHz ?? 0,
                Channels = probed?.Channels ?? 0
            };

            var existing = _library.FindOriginalByVideoId(videoId);
            if (existing is not null && File.Exists(existing.FullPath))
            {
                if (!string.Equals(Path.GetFullPath(existing.FullPath), Path.GetFullPath(candidate.FullPath), StringComparison.OrdinalIgnoreCase)
                    && StorageFileHelper.TryDeleteFile(candidate.FullPath))
                {
                    _workspace.NotifyStorageChanged();
                }

                return existing;
            }

            return _library.Add(candidate);
        }
        catch
        {
            if (StorageFileHelper.TryDeleteFile(finalFilePath))
            {
                _workspace.NotifyStorageChanged();
            }

            throw;
        }
        finally
        {
            finalPathReservation?.Dispose();
        }
    }

    private (string FinalPath, WriteReservation Reservation) MoveDownloadedFileToRoot(string downloadedFilePath, string stagingDir)
    {
        var fullDownloadedPath = Path.GetFullPath(downloadedFilePath);
        if (!WorkspacePathGuard.IsWithinRoot(stagingDir, fullDownloadedPath))
        {
            // Already outside the staging folder (e.g. pre-populated test double path).
            var existingReservation = _workspace.ReserveWrite(0, fullDownloadedPath);
            return (fullDownloadedPath, existingReservation);
        }

        var baseName = Path.GetFileNameWithoutExtension(fullDownloadedPath);
        var extension = Path.GetExtension(fullDownloadedPath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "download";
        }

        var (uniqueBaseName, reservation) = _workspace.ReserveUniqueFileName(
            baseName,
            extension);
        var destinationPath = Path.Combine(_workspaceRootPath, uniqueBaseName + extension);

        try
        {
            File.Move(fullDownloadedPath, destinationPath);
            return (destinationPath, reservation);
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(destinationPath);
            reservation.Dispose();
            throw;
        }
    }

    private static void DeleteFiles(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            StorageFileHelper.TryDeleteFile(path);
        }
    }

    private AudioFile NormalizeForWorkspace(AudioFile file)
    {
        if (file.Duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(file), "Track duration cannot be negative.");
        }

        var normalized = file with { DirectoryPath = _workspaceRootPath };
        if (normalized.SizeBytes <= 0
            && !string.IsNullOrEmpty(normalized.FullPath)
            && File.Exists(normalized.FullPath))
        {
            normalized = normalized with { SizeBytes = new FileInfo(normalized.FullPath).Length };
        }

        return normalized;
    }
}
