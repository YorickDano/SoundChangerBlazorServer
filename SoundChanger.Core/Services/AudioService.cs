using System.Buffers;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// Thread-safe audio operations backed by a workspace's unified <see cref="AudioLibrary"/>
/// and <see cref="UserWorkspace.WriteNewFileAsync"/> write pipeline.
/// </summary>
public sealed class AudioService
{
    private const int UploadCopyBufferSize = 81920;
    internal const string StagedUploadName = "upload.bin";

    private readonly AudioLibrary _library;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly UserWorkspace _workspace;
    private readonly ILogger<AudioService> _logger;

    internal AudioService(
        AudioLibrary library,
        IYoutubeDownloader youtubeDownloader,
        UserWorkspace workspace,
        ILogger<AudioService> logger)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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

    public Task<AudioFile> LoadYoutubeVideoAsync(
        string videoId,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null) =>
        LoadYoutubeVideoCoreAsync(videoId, allowSealedWorkspace: false, progress, cancellationToken);

    internal Task<AudioFile> LoadYoutubeVideoForQueuedJobAsync(
        string videoId,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken) =>
        LoadYoutubeVideoCoreAsync(videoId, allowSealedWorkspace: true, progress, cancellationToken);

    private async Task<AudioFile> LoadYoutubeVideoCoreAsync(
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
        EnsureWorkspaceCanExecute(allowSealedWorkspace);
        var source = GetRequiredSource(sourceId);

        var original = _library.GetSource(source);
        using var inputGuard = ReserveInputs(source, original);

        var info = await GetEditInputInfoAsync(source, original, settings.OutputFormat, cancellationToken)
            .ConfigureAwait(false);

        var limits = _workspace.Limits;
        var outputDuration = info.Duration / settings.Tempo;
        if (outputDuration > limits.MaxOutputDuration)
        {
            throw UserFacingException.OutputTooLong(outputDuration, limits.MaxOutputDuration);
        }

        var effectiveBitrate = AudioRanges.ResolveEffectiveBitrateKbps(
            settings.OutputFormat,
            settings.Mp3BitrateKbps,
            info.SampleRateHz,
            info.Channels,
            settings.Quality);

        var estimatedBytes = AudioSizeEstimator.ReservationBytes(
            outputDuration,
            settings.OutputFormat,
            settings.Mp3BitrateKbps,
            settings.Quality,
            info.SampleRateHz,
            info.Channels,
            source.Cover);

        AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, settings.OutputFormat);

        var target = source with
        {
            Id = 0,
            DirectoryPath = _workspace.RootPath,
            Extension = settings.OutputFormat.GetExtension(),
            FileNameWithoutExtension = AudioFileName.ForEffects(source.Title, settings, effectiveBitrate),
            Kind = AudioFileKind.Effect,
            Edits = source.Edits.Add(new AudioEdit.Effects(settings)),
            RetainedSourceInfo = null,
            ParentId = source.Id,
            Tempo = settings.Tempo,
            Pitch = settings.Pitch
        };
        var processingOptions = BuildProcessingOptions(original, target, outputDuration, progress);

        return await RenderVersionToWorkspaceAsync(
            original,
            target,
            source.Title,
            effectiveBitrate,
            estimatedBytes,
            processingOptions,
            allowSealedWorkspace,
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
        if (!settings.HasValidRange)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "The cut range is invalid.");
        }

        EnsureWorkspaceCanExecute(allowSealedWorkspace);
        var source = GetRequiredSource(sourceId);

        var original = _library.GetSource(source);
        using var inputGuard = ReserveInputs(source, original);

        var info = await GetEditInputInfoAsync(source, original, settings.OutputFormat, cancellationToken)
            .ConfigureAwait(false);

        var effectiveBitrate = AudioRanges.ResolveEffectiveBitrateKbps(
            settings.OutputFormat,
            settings.Mp3BitrateKbps,
            info.SampleRateHz,
            info.Channels);

        var expectedDuration = EstimateCutDuration(info.Duration, settings);
        var estimatedBytes = AudioSizeEstimator.ReservationBytes(
            expectedDuration,
            settings.OutputFormat,
            settings.Mp3BitrateKbps,
            sampleRateHz: info.SampleRateHz,
            channels: info.Channels,
            cover: source.Cover);

        AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, settings.OutputFormat);

        var modeLabel = settings.Mode == AudioCutMode.RemoveSelection ? "Cut Out" : "Trimmed";
        var target = source with
        {
            Id = 0,
            Title = $"{source.Title} ({modeLabel})",
            DirectoryPath = _workspace.RootPath,
            Extension = settings.OutputFormat.GetExtension(),
            FileNameWithoutExtension = AudioFileName.ForCut(source.Title, settings, effectiveBitrate),
            Kind = AudioFileKind.Cut,
            Edits = source.Edits.Add(new AudioEdit.Cut(settings, info.Duration)),
            RetainedSourceInfo = null,
            ParentId = source.Id
        };
        var cutOptions = BuildProcessingOptions(original, target, expectedDuration, progress);

        return await RenderVersionToWorkspaceAsync(
            original,
            target,
            source.Title,
            effectiveBitrate,
            estimatedBytes,
            cutOptions,
            allowSealedWorkspace,
            cancellationToken).ConfigureAwait(false);
    }

    private Task<AudioFile> RenderVersionToWorkspaceAsync(
        AudioFile original,
        AudioFile target,
        string sourceTitle,
        int mp3BitrateKbps,
        long estimatedBytes,
        AudioProcessingOptions options,
        bool allowSealedWorkspace,
        CancellationToken cancellationToken) =>
        _workspace.WriteNewFileAsync(
            new WriteRequest(
                target,
                estimatedBytes,
                AudioJobKind.Processing,
                async (staging, ct) =>
                {
                    var outputPath = staging.GetPath("out" + target.Extension);
                    var renderedInfo = await AudioProcessor.RenderVersionAsync(
                        original.RetainedSourcePath ?? original.FullPath,
                        outputPath,
                        target.Edits,
                        mp3BitrateKbps,
                        options,
                        ct).ConfigureAwait(false);
                    if (target.Extension == ".m4a" && renderedInfo.Duration > TimeSpan.Zero)
                    {
                        var average = AudioRanges.AverageFileBitrateKbps(new FileInfo(outputPath).Length, renderedInfo.Duration);
                        var name = target.Edits[^1] switch
                        {
                            AudioEdit.Effects edit => AudioFileName.ForEffects(sourceTitle, edit.Settings, average),
                            AudioEdit.Cut edit => AudioFileName.ForCut(sourceTitle, edit.Settings, average),
                            _ => throw new InvalidOperationException("Unsupported edit type.")
                        };
                        return new ProducedFile(outputPath, renderedInfo, target with { FileNameWithoutExtension = name });
                    }

                    return new ProducedFile(outputPath, renderedInfo);
                })
            {
                AllowSealedWorkspace = allowSealedWorkspace
            },
            cancellationToken);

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

        AudioMediaInfo sourceInfo;
        if (source.Duration > TimeSpan.Zero)
        {
            sourceInfo = source.MediaInfo;
        }
        else
        {
            using var probeGuard = _workspace.ReserveWrite(0, source.FullPath);
            sourceInfo = await MediaProbe.ProbeOrThrowAsync(source.FullPath, cancellationToken, _logger)
                .ConfigureAwait(false);
        }

        var estimatedBytes = AudioSizeEstimator.EstimateBytes(
            sourceInfo.Duration,
            AudioOutputFormat.Mp3,
            sampleRateHz: sourceInfo.SampleRateHz,
            cover: source.Cover);

        var conversionOptions = new AudioProcessingOptions(
            MaxOutputDuration: _workspace.Limits.MaxOutputDuration,
            MaxOutputBytes: _workspace.QuotaBytes,
            KnownSourceInfo: sourceInfo,
            Cover: source.Cover,
            Metadata: new AudioMetadata(source.Title, source.Author),
            ExpectedOutputDuration: sourceInfo.Duration,
            Progress: progress,
            Logger: _logger);

        var target = source with
        {
            Id = 0,
            DirectoryPath = _workspace.RootPath,
            Extension = ".mp3",
            Kind = AudioFileKind.Converted,
            RetainedSourceInfo = null,
            ParentId = source.Id,
            Duration = sourceInfo.Duration
        };

        return await _workspace.WriteNewFileAsync(
            new WriteRequest(
                target,
                estimatedBytes,
                AudioJobKind.Processing,
                async (staging, ct) =>
                {
                    var outputPath = staging.GetPath("out.mp3");
                    var renderedInfo = await AudioProcessor.ConvertToMp3Async(
                        source.FullPath,
                        outputPath,
                        AudioRanges.DefaultMp3BitrateKbps,
                        channels: null,
                        conversionOptions,
                        ct).ConfigureAwait(false);
                    return new ProducedFile(outputPath, renderedInfo);
                })
            {
                PinnedInputs = [source.FullPath],
                AllowSealedWorkspace = allowSealedWorkspace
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

    public async Task<AudioFile> ImportUploadAsync(
        string fileName,
        long declaredSizeBytes,
        Stream contentStream,
        CancellationToken cancellationToken = default,
        Guid? uploadId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(contentStream);
        _workspace.EnsureAcceptingNewWork();

        var maxUploadBytes = _workspace.Limits.MaxUploadBytes;
        if (declaredSizeBytes <= 0)
        {
            throw UserFacingException.UnreadableAudio();
        }

        if (declaredSizeBytes > maxUploadBytes)
        {
            throw UserFacingException.UploadTooLarge(maxUploadBytes);
        }

        var originalName = Path.GetFileName(fileName);
        var title = AudioFileName.ToTitle(Path.GetFileNameWithoutExtension(originalName));
        var safeStem = AudioFileName.Sanitize(title);

        // Open staging and stream upload OUTSIDE any job slot so slow clients cannot
        // occupy CPU lanes while transferring bytes.
        using var staging = _workspace.OpenStaging(declaredSizeBytes);
        var stagingPath = staging.GetPath(StagedUploadName);

        var written = await WriteUploadedFileAsync(
            declaredSizeBytes,
            contentStream,
            stagingPath,
            maxUploadBytes,
            cancellationToken).ConfigureAwait(false);

        staging.Reservation.MarkWritten(written);

        var inspection = await MediaProbe.InspectUploadAsync(stagingPath, cancellationToken, _logger)
            .ConfigureAwait(false);
        if (inspection.MediaInfo.Duration > _workspace.Limits.MaxTrackDuration)
        {
            throw UserFacingException.TrackTooLong(
                inspection.MediaInfo.Duration,
                _workspace.Limits.MaxTrackDuration);
        }

        CoverArt? cover = null;
        if (inspection.CoverStreamIndex is { } index && RemainingCoverBytes > 0)
        {
            var extracted = await CoverArtExtractor.TryExtractAsync(stagingPath, index, cancellationToken, _logger)
                .ConfigureAwait(false);
            if (extracted is not null && extracted.Jpeg.Length <= RemainingCoverBytes)
            {
                cover = extracted;
            }
        }

        var extension = inspection.Disposition switch
        {
            MediaUploadDisposition.KeepAsMp3 => ".mp3",
            MediaUploadDisposition.KeepAsWav => ".wav",
            MediaUploadDisposition.KeepAsFlac => ".flac",
            MediaUploadDisposition.KeepAsM4a => ".m4a",
            MediaUploadDisposition.KeepAsOgg => ".ogg",
            MediaUploadDisposition.KeepAsWebm => ".webm",
            MediaUploadDisposition.TranscodeToMp3 => ".mp3",
            _ => throw UserFacingException.UnreadableAudio()
        };

        var template = new AudioFile
        {
            Title = title,
            FileNameWithoutExtension = safeStem,
            Extension = extension,
            DirectoryPath = _workspace.RootPath,
            Kind = AudioFileKind.Original,
            Cover = cover
        };

        if (inspection.Disposition == MediaUploadDisposition.TranscodeToMp3)
        {
            var sourceInfo = inspection.MediaInfo;
            var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(
                sourceInfo.Duration,
                AudioOutputFormat.Mp3,
                sampleRateHz: sourceInfo.SampleRateHz);
            var deviationCapSeconds = Math.Min(
                _workspace.Limits.MaxTrackDuration.TotalSeconds + 1.0,
                MediaProbe.MaxAllowedDurationSeconds(sourceInfo.Duration));
            var baseOptions = new AudioProcessingOptions(
                MaxOutputDuration: TimeSpan.FromSeconds(Math.Max(0.5, deviationCapSeconds)),
                MaxOutputBytes: _workspace.QuotaBytes,
                KnownSourceInfo: sourceInfo,
                Cover: cover,
                Metadata: new AudioMetadata(title, null),
                Logger: _logger);

            return await _workspace.WriteNewFileAsync(
                new WriteRequest(
                    template,
                    estimatedMp3Bytes,
                    AudioJobKind.Processing,
                    async (area, ct) =>
                    {
                        var options = baseOptions;
                        if (cover is { } picture)
                        {
                            try
                            {
                                area.ReserveAdditionalBytes(picture.Jpeg.Length);
                            }
                            catch (UserFacingException)
                            {
                                // A thumbnail must not prevent an otherwise valid audio upload.
                                options = options with { Cover = null };
                            }
                        }

                        var outputPath = area.GetPath("out.mp3");
                        await AudioProcessor.ConvertToMp3Async(
                            stagingPath,
                            outputPath,
                            AudioRanges.DefaultMp3BitrateKbps,
                            channels: null,
                            options,
                            cancellationToken: ct).ConfigureAwait(false);

                        return new ProducedFile(
                            outputPath,
                            Info: null,
                            Template: template with { Cover = options.Cover, RetainedSourceInfo = sourceInfo },
                            RetainedSourcePath: stagingPath);
                    })
                {
                    Staging = staging,
                    UploadId = uploadId ?? Guid.NewGuid(),
                    AllowSealedWorkspace = true,
                    ValidateAfterProbe = (_, probed) =>
                    {
                        if (probed is null || probed.Value.Duration <= TimeSpan.Zero)
                        {
                            throw UserFacingException.UnreadableAudio();
                        }

                        if (MediaProbe.IsDurationDeviationExceeded(probed.Value.Duration, sourceInfo.Duration))
                        {
                            throw UserFacingException.UnreadableAudio();
                        }

                        if (probed.Value.Duration > _workspace.Limits.MaxTrackDuration)
                        {
                            throw UserFacingException.TrackTooLong(probed.Value.Duration, _workspace.Limits.MaxTrackDuration);
                        }
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (inspection.Disposition == MediaUploadDisposition.KeepAsWav)
        {
            return await _workspace.WriteNewFileAsync(
                new WriteRequest(
                    template,
                    EstimatedBytes: 0,
                    JobKind: null,
                    (area, _) =>
                    {
                        var outputPath = area.GetPath("out.wav");
                        File.Move(stagingPath, outputPath);
                        return Task.FromResult(new ProducedFile(outputPath, inspection.MediaInfo));
                    })
                {
                    Staging = staging,
                    AllowSealedWorkspace = true
                },
                cancellationToken).ConfigureAwait(false);
        }

        return await StoreNativeUploadAsync(staging, template, inspection.MediaInfo, cancellationToken)
            .ConfigureAwait(false);
    }

    internal Task<AudioFile> StoreNativeUploadAsync(
        StagingArea staging,
        AudioFile template,
        AudioMediaInfo mediaInfo,
        CancellationToken cancellationToken) =>
        _workspace.WriteNewFileAsync(
            new WriteRequest(
                template,
                EstimatedBytes: 0,
                JobKind: null,
                async (area, ct) =>
                {
                    var stagingPath = area.GetPath(StagedUploadName);
                    var verified = await MediaProbe.VerifyUploadDurationAsync(
                        stagingPath,
                        mediaInfo.Duration,
                        _workspace.Limits,
                        _workspace.Clock,
                        ct).ConfigureAwait(false);

                    var outputPath = area.GetPath("out" + template.Extension);
                    File.Move(stagingPath, outputPath);
                    return new ProducedFile(outputPath, mediaInfo with { Duration = verified });
                })
            {
                Staging = staging,
                AllowSealedWorkspace = true
            },
            cancellationToken);

    private static async Task<long> WriteUploadedFileAsync(
        long declaredSizeBytes,
        Stream contentStream,
        string destinationPath,
        long maxUploadBytes,
        CancellationToken cancellationToken)
    {
        await using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: UploadCopyBufferSize,
            useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(UploadCopyBufferSize);
        long totalRead = 0;
        try
        {
            while (true)
            {
                var read = await contentStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > declaredSizeBytes)
                {
                    throw totalRead > maxUploadBytes
                        ? UserFacingException.UploadTooLarge(maxUploadBytes)
                        : UserFacingException.UnreadableAudio();
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (totalRead == 0)
        {
            throw UserFacingException.UnreadableAudio();
        }

        return totalRead;
    }

    private AudioFile GetRequiredSource(int sourceId) =>
        _library.TryGetById(sourceId)
        ?? throw new KeyNotFoundException($"Audio track with id {sourceId} was not found.");

    private async Task<AudioMediaInfo> GetEditInputInfoAsync(
        AudioFile source, AudioFile original, AudioOutputFormat format, CancellationToken cancellationToken)
    {
        if (source.Edits.IsEmpty)
        {
            return await MediaProbe.GetOrProbeAsync(original.RetainedSourcePath ?? original.FullPath,
                original.RetainedSourceInfo ?? original.MediaInfo, format, cancellationToken, _logger).ConfigureAwait(false);
        }

        return GetEditInputInfo(source, original);
    }

    internal AudioMediaInfo GetQueuedInputInfo(AudioFile source) =>
        GetEditInputInfo(source, _library.FindSource(source) ?? source);

    private static AudioMediaInfo GetEditInputInfo(AudioFile source, AudioFile original)
    {
        if (source.Edits.IsEmpty)
        {
            return original.RetainedSourceInfo ?? original.MediaInfo;
        }

        // The parent duration is measured before encoding, while its stored sample rate reflects
        // the encoded container (e.g. Opus always reports 48 kHz; MP3 snaps down). Replay always
        // starts from the original clamped rate and applies each Quality edit in order.
        var originalRate = FfmpegProcessHelper.ClampInternalSampleRate(
            (original.RetainedSourceInfo ?? original.MediaInfo).SampleRateHz);
        if (originalRate is > 0)
        {
            var pipelineRate = originalRate.Value;
            foreach (var edit in source.Edits.OfType<AudioEdit.Effects>())
            {
                pipelineRate = AudioRanges.ResolveOutputSampleRate(pipelineRate, edit.Settings.Quality);
            }

            return source.MediaInfo with { SampleRateHz = pipelineRate };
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
        AudioFile target,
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
            Metadata: new AudioMetadata(target.Title, target.Author),
            ExpectedOutputDuration: expectedOutputDuration,
            Progress: progress,
            Logger: _logger);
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
        if (allowSealedWorkspace)
        {
            _workspace.EnsureOpen();
            return;
        }

        _workspace.EnsureAcceptingNewWork();
    }

    private async Task<AudioFile> DownloadAndRegisterAsync(
        string videoId,
        bool allowSealedWorkspace,
        IProgress<AudioJobProgress>? progress,
        CancellationToken cancellationToken)
    {
        var template = new AudioFile
        {
            Kind = AudioFileKind.Original,
            VideoId = videoId,
            FileNameWithoutExtension = videoId
        };

        var added = await _workspace.WriteNewFileAsync(
            new WriteRequest(
                template,
                _workspace.Limits.MaxDownloadBytes,
                AudioJobKind.Download,
                async (staging, ct) =>
                {
                    var (track, path) = await _youtubeDownloader
                        .DownloadAudioAsync(videoId, staging.DirectoryPath, ct, progress)
                        .ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(path))
                    {
                        throw new UserFacingException("Could not download this track. It may be unavailable or blocked by YouTube.");
                    }

                    var baseName = Path.GetFileNameWithoutExtension(path);
                    if (string.IsNullOrWhiteSpace(baseName))
                    {
                        baseName = "download";
                    }

                    var thumbnailUrl = string.IsNullOrWhiteSpace(track.ThumbnailUrl) ? null : track.ThumbnailUrl;
                    CoverArt? cover = null;
                    if (thumbnailUrl is not null && RemainingCoverBytes > 0)
                    {
                        var fetched = await _youtubeDownloader
                            .TryFetchThumbnailAsync(thumbnailUrl, ct)
                            .ConfigureAwait(false);
                        if (fetched is not null && fetched.Jpeg.Length <= RemainingCoverBytes)
                        {
                            cover = fetched;
                        }
                    }

                    var updatedTemplate = template with
                    {
                        FileNameWithoutExtension = baseName,
                        Extension = Path.GetExtension(path).ToLowerInvariant(),
                        Title = string.IsNullOrWhiteSpace(track.Title) ? baseName : track.Title,
                        Author = track.ChannelTitle?.Replace("- Topic", string.Empty).Trim(),
                        ThumbnailUrl = thumbnailUrl,
                        Cover = cover
                    };

                    return new ProducedFile(path, Info: null, updatedTemplate);
                })
            {
                AllowSealedWorkspace = allowSealedWorkspace,
                ValidateAfterProbe = (path, probed) =>
                {
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext is ".m4a" or ".webm")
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
                }
            },
            cancellationToken).ConfigureAwait(false);

        var existing = _library.FindOriginalByVideoId(videoId);
        if (existing is not null && existing.Id != added.Id && File.Exists(existing.FullPath))
        {
            _library.Remove(added.Id, beforeNotify: DeleteFiles);
            return existing;
        }

        return added;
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

        var normalized = file with { DirectoryPath = _workspace.RootPath };
        if (File.Exists(normalized.FullPath))
        {
            normalized = normalized with { SizeBytes = new FileInfo(normalized.FullPath).Length };
        }

        if (normalized.RetainedSourcePath is { } source && File.Exists(source))
        {
            normalized = normalized with { RetainedSourceSizeBytes = new FileInfo(source).Length };
        }

        return normalized;
    }
}
