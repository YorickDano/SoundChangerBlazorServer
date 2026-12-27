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

    public int RemainingCoverBytes => _library.RemainingCoverBytes;

    public CoverArt? FindCover(string id) => _library.FindCover(id);

    public AudioFile? TryGetById(int id) => _library.TryGetById(id);

    public IReadOnlyList<AudioFile> GetTracks() => _library.GetTracks();

    public IReadOnlyList<AudioFile> GetTracks(AudioFileKind kind) => _library.GetTracks(kind);

    public void DeleteTrack(int id)
    {
        _workspace.EnsureAcceptingNewWork();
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

    public Task<AudioFile?> LoadYoutubeVideoAsync(
        string videoId,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null) =>
        LoadYoutubeVideoCoreAsync(videoId, allowSealedWorkspace: false, progress, cancellationToken);

    internal Task<AudioFile?> LoadYoutubeVideoForQueuedJobAsync(
        string videoId,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken) =>
        LoadYoutubeVideoCoreAsync(videoId, allowSealedWorkspace: true, progress, cancellationToken);

    private async Task<AudioFile?> LoadYoutubeVideoCoreAsync(
        string videoId,
        bool allowSealedWorkspace,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken)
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

        return await DownloadAndRegisterAsync(videoId, allowSealedWorkspace, progress, cancellationToken).ConfigureAwait(false);
    }

    public Task<AudioFile> ApplyEffectsAsync(
        int sourceId,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null) =>
        ApplyEffectsCoreAsync(sourceId, settings, allowSealedWorkspace: false, progress, cancellationToken);

    internal Task<AudioFile> ApplyEffectsForQueuedJobAsync(
        int sourceId,
        AudioEffectsSettings settings,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken) =>
        ApplyEffectsCoreAsync(sourceId, settings, allowSealedWorkspace: true, progress, cancellationToken);

    private async Task<AudioFile> ApplyEffectsCoreAsync(
        int sourceId,
        AudioEffectsSettings settings,
        bool allowSealedWorkspace,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = settings.Normalized();
        EnsureWorkspaceCanExecute(allowSealedWorkspace);
        var source = GetRequiredSource(sourceId);

        var original = _library.GetSource(source);
        using var inputGuard = ReserveInputs(source, original);

        var info = await GetEditInputInfoAsync(source, original, snapshot.OutputFormat, cancellationToken)
            .ConfigureAwait(false);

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
            info.Channels,
            source.Cover);

        AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, snapshot.OutputFormat);

        var processingOptions = BuildProcessingOptions(original, outputDuration, progress);
        var target = source with
        {
            Id = 0,
            DirectoryPath = _workspaceRootPath,
            Extension = snapshot.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav",
            FileNameWithoutExtension = AudioFileName.ForEffects(source.Title, snapshot),
            Kind = AudioFileKind.Effect,
            Edits = source.Edits.Add(new AudioEdit.Effects(snapshot)),
            RetainedSourceInfo = null,
            ParentId = source.Id,
            Tempo = snapshot.Tempo,
            Pitch = snapshot.Pitch
        };

        return await _workspace.RenderNewFileAsync(
            target,
            estimatedBytes,
            AudioJobKind.Processing,
            async (outputPath, ct) => await AudioProcessor.RenderVersionAsync(
                original.RetainedSourcePath ?? original.FullPath,
                outputPath,
                target.Edits,
                snapshot.Mp3BitrateKbps,
                processingOptions,
                ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<AudioFile> CutAsync(
        int sourceId,
        AudioCutSettings settings,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null) =>
        CutCoreAsync(sourceId, settings, allowSealedWorkspace: false, progress, cancellationToken);

    internal Task<AudioFile> CutForQueuedJobAsync(
        int sourceId,
        AudioCutSettings settings,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken) =>
        CutCoreAsync(sourceId, settings, allowSealedWorkspace: true, progress, cancellationToken);

    private async Task<AudioFile> CutCoreAsync(
        int sourceId,
        AudioCutSettings settings,
        bool allowSealedWorkspace,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken)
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

        EnsureWorkspaceCanExecute(allowSealedWorkspace);
        var source = GetRequiredSource(sourceId);

        var original = _library.GetSource(source);
        using var inputGuard = ReserveInputs(source, original);

        var info = await GetEditInputInfoAsync(source, original, snapshot.OutputFormat, cancellationToken)
            .ConfigureAwait(false);

        var expectedDuration = EstimateCutDuration(info.Duration, snapshot);
        var estimatedBytes = AudioSizeEstimator.EstimateBytes(
            expectedDuration,
            snapshot.OutputFormat,
            snapshot.Mp3BitrateKbps,
            sampleRateHz: info.SampleRateHz,
            channels: info.Channels,
            cover: source.Cover);

        AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, snapshot.OutputFormat);

        var modeLabel = snapshot.Mode == AudioCutMode.RemoveSelection ? "Cut Out" : "Trimmed";
        var cutOptions = BuildProcessingOptions(original, expectedDuration, progress);
        var target = source with
        {
            Id = 0,
            Title = $"{source.Title} ({modeLabel})",
            DirectoryPath = _workspaceRootPath,
            Extension = snapshot.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav",
            FileNameWithoutExtension = AudioFileName.ForCut(source.Title, snapshot),
            Kind = AudioFileKind.Cut,
            Edits = source.Edits.Add(new AudioEdit.Cut(snapshot, info.Duration)),
            RetainedSourceInfo = null,
            ParentId = source.Id
        };

        return await _workspace.RenderNewFileAsync(
            target,
            estimatedBytes,
            AudioJobKind.Processing,
            async (outputPath, ct) => await AudioProcessor.RenderVersionAsync(
                original.RetainedSourcePath ?? original.FullPath,
                outputPath,
                target.Edits,
                snapshot.Mp3BitrateKbps,
                cutOptions,
                ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<AudioFile> ConvertToMp3Async(
        int sourceId,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null) =>
        ConvertToMp3CoreAsync(sourceId, allowSealedWorkspace: false, progress, cancellationToken);

    internal Task<AudioFile> ConvertToMp3ForQueuedJobAsync(
        int sourceId,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken) =>
        ConvertToMp3CoreAsync(sourceId, allowSealedWorkspace: true, progress, cancellationToken);

    private async Task<AudioFile> ConvertToMp3CoreAsync(
        int sourceId,
        bool allowSealedWorkspace,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken)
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

        EnsureWorkspaceCanExecute(allowSealedWorkspace);
        using var inputGuard = _workspace.ReserveWrite(0, source.FullPath);

        var sourceInfo = source.Duration > TimeSpan.Zero
            ? source.MediaInfo
            : await MediaProbe.ProbeOrThrowAsync(source.FullPath, cancellationToken).ConfigureAwait(false);
        var estimatedBytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3, cover: source.Cover);

        var conversionOptions = new AudioProcessingOptions(
            MaxOutputDuration: _workspace.Limits.MaxOutputDuration,
            MaxOutputBytes: _workspace.QuotaBytes,
            KnownSourceInfo: sourceInfo,
            Cover: source.Cover,
            ExpectedOutputDuration: sourceInfo.Duration,
            Progress: progress);

        var target = source with
        {
            Id = 0,
            DirectoryPath = _workspaceRootPath,
            Extension = ".mp3",
            Kind = AudioFileKind.Converted,
            RetainedSourceInfo = null,
            ParentId = source.Id,
            Duration = sourceInfo.Duration
        };

        return await _workspace.RenderNewFileAsync(
            target,
            estimatedBytes,
            AudioJobKind.Processing,
            async (outputPath, ct) => await AudioProcessor.ConvertToMp3Async(
                source.FullPath,
                outputPath,
                AudioRanges.DefaultMp3BitrateKbps,
                channels: null,
                conversionOptions,
                ct).ConfigureAwait(false),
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

    private AudioFile GetRequiredSource(int sourceId)
    {
        if (!_library.HasTracks)
        {
            throw new InvalidOperationException("No audio file is loaded.");
        }

        return _library.TryGetById(sourceId)
               ?? throw new KeyNotFoundException($"Audio track with id {sourceId} was not found.");
    }

    private static async Task<AudioMediaInfo> GetEditInputInfoAsync(
        AudioFile source, AudioFile original, AudioOutputFormat format, CancellationToken cancellationToken)
    {
        if (source.Edits.IsEmpty)
        {
            return await MediaProbe.GetOrProbeAsync(original.RetainedSourcePath ?? original.FullPath,
                original.RetainedSourceInfo ?? original.MediaInfo, format, cancellationToken).ConfigureAwait(false);
        }

        // The parent duration is measured before encoding. Its MP3 sample rate may have
        // been rounded down by the encoder, even though the float pipeline still runs at
        // the original rate. Only an explicit Quality edit resamples the pipeline itself.
        if (format == AudioOutputFormat.Wav && source.IsMp3
            && !source.Edits.OfType<AudioEdit.Effects>().Any(e => !AudioRanges.IsNeutralQuality(e.Settings.Quality)))
        {
            var originalRate = (original.RetainedSourceInfo ?? original.MediaInfo).SampleRateHz;
            return source.MediaInfo with { SampleRateHz = originalRate };
        }

        return source.MediaInfo;
    }

    private WriteReservation ReserveInputs(AudioFile source, AudioFile original)
    {
        // Providers call upstream Read recursively. Bound stack usage and per-job DSP state.
        if (source.Edits.Count >= 64)
        {
            throw new UserFacingException("This version has reached the limit of 64 edits. Choose an earlier version.");
        }

        var guard = _workspace.ReserveWrite(0, original.RetainedSourcePath is { } retained
            ? [source.FullPath, original.FullPath, retained]
            : [source.FullPath, original.FullPath]);
        if (_library.TryGetById(source.Id) is null || _library.TryGetById(original.Id) is null)
        {
            guard.Dispose();
            throw UserFacingException.SourceTrackDeleted();
        }

        return guard;
    }

    private AudioProcessingOptions BuildProcessingOptions(
        AudioFile source,
        TimeSpan? expectedOutputDuration = null,
        IProgress<AudioJobProgress>? progress = null)
    {
        var limits = _workspace.Limits;
        // Processed tracks (e.g. a 30-min source slowed to 0.5x = 60 min) are legitimately
        // allowed up to MaxOutputDuration when re-edited or cut.
        var maxInputDuration = source.IsProcessed
            ? TimeSpan.FromTicks(Math.Max(limits.MaxTrackDuration.Ticks, limits.MaxOutputDuration.Ticks))
            : limits.MaxTrackDuration;

        return new AudioProcessingOptions(
            MaxInputDuration: maxInputDuration,
            MaxOutputDuration: limits.MaxOutputDuration,
            MaxOutputBytes: _workspace.QuotaBytes,
            KnownSourceInfo: source.RetainedSourceInfo ?? source.MediaInfo,
            Cover: source.Cover,
            ExpectedOutputDuration: expectedOutputDuration,
            Progress: progress);
    }

    private static TimeSpan EstimateCutDuration(TimeSpan sourceDuration, AudioCutSettings settings)
    {
        var totalSeconds = Math.Max(0, sourceDuration.TotalSeconds);
        var start = Math.Clamp(settings.StartSeconds, 0, totalSeconds);
        var end = Math.Clamp(settings.EndSeconds, start, totalSeconds);
        var selection = Math.Max(0, end - start);

        var expectedSeconds = settings.Mode == AudioCutMode.RemoveSelection
            ? Math.Max(0, totalSeconds - selection - Math.Min(settings.CrossfadeSeconds, Math.Min(start, totalSeconds - end)))
            : selection;
        return TimeSpan.FromSeconds(expectedSeconds);
    }

    private void EnsureWorkspaceCanExecute(bool allowSealedWorkspace)
    {
        if (allowSealedWorkspace && _workspace is UserWorkspace concrete)
        {
            concrete.EnsureOpen();
            return;
        }

        _workspace.EnsureAcceptingNewWork();
    }

    private async Task<AudioFile?> DownloadAndRegisterAsync(
        string videoId,
        bool allowSealedWorkspace,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken)
    {
        EnsureWorkspaceCanExecute(allowSealedWorkspace);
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
                        .DownloadAudioAsync(videoId, stagingDir, ct, progress)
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
                    _workspace.VerifyWithinQuota();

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

            // Post-job probe and registration use CancellationToken.None (CORE-13); None is safe: ffprobe is bounded by MediaProbe.ProbeTimeout.
            var probed = await MediaProbe.ProbeAsync(downloaded.FilePath, CancellationToken.None)
                .ConfigureAwait(false);
            var baseFile = AudioFile.FromFilePath(downloaded.FilePath, _workspaceRootPath);
            if (baseFile.Extension is ".m4a" or ".webm")
            {
                if (probed is null)
                {
                    throw UserFacingException.UnreadableAudio();
                }

                if (probed.Value.Duration > _workspace.Limits.MaxTrackDuration)
                {
                    throw UserFacingException.TrackTooLong(probed.Value.Duration, _workspace.Limits.MaxTrackDuration);
                }
            }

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
