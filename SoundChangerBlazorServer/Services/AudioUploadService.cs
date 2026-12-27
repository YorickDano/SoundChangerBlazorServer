using System.Buffers;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Handles the browser-only file upload and conversion flow scoped to a single
/// user or guest workspace. All uploads stage into a reserved <c>.upload</c> file,
/// are inspected via <see cref="MediaProbe"/> before promotion or transcoding,
/// and the resulting <see cref="AudioFile"/> is registered in the workspace library
/// before path reservations are released.
/// </summary>
public sealed class AudioUploadService
{
    private const string StagingExtension = ".upload";
    private const int CopyBufferSize = 81920;

    public async Task<AudioFile> SaveUploadAsync(
        IUserWorkspace workspace,
        string fileName,
        long declaredSizeBytes,
        Stream contentStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(contentStream);
        workspace.EnsureAcceptingNewWork();

        // Check declared size up front for a friendly error; ReserveWrite prevents
        // concurrent uploads from racing past the quota, and WriteUploadedFileWithReservationAsync enforces
        // the real streamed byte count without trusting Content-Length.
        var maxUploadBytes = workspace.Limits.MaxUploadBytes;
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
        var (uniqueBaseName, nameReservation) = workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(title),
            StagingExtension, AudioFile.RetainedSourceExtension,
            ".mp3", ".wav", ".flac", ".m4a", ".webm", ".ogg");

        var stagingPath = Path.Combine(workspace.RootPath, uniqueBaseName + StagingExtension);
        string? promotedPath = null;
        string? retainedPath = null;

        var baseFile = new AudioFile
        {
            Title = title,
            FileNameWithoutExtension = uniqueBaseName,
            DirectoryPath = workspace.RootPath,
            Kind = AudioFileKind.Original,
            SizeBytes = declaredSizeBytes
        };

        using (nameReservation)
        {
            try
            {
                await WriteUploadedFileWithReservationAsync(
                    workspace,
                    contentStream,
                    declaredSizeBytes,
                    stagingPath,
                    maxUploadBytes,
                    cancellationToken).ConfigureAwait(false);

                var inspection = await MediaProbe.InspectUploadAsync(stagingPath, cancellationToken)
                    .ConfigureAwait(false);
                if (inspection.MediaInfo.Duration > workspace.Limits.MaxTrackDuration)
                {
                    throw UserFacingException.TrackTooLong(
                        inspection.MediaInfo.Duration,
                        workspace.Limits.MaxTrackDuration);
                }

                if (inspection.CoverStreamIndex is { } index && workspace.AudioService.RemainingCoverBytes > 0)
                {
                    var cover = await CoverArtExtractor.TryExtractAsync(stagingPath, index, cancellationToken).ConfigureAwait(false);
                    if (cover is not null && cover.Jpeg.Length <= workspace.AudioService.RemainingCoverBytes)
                    {
                        baseFile = baseFile with { Cover = cover };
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
                var target = baseFile with { Extension = extension };
                promotedPath = target.FullPath;
                AudioFile finalFile;
                if (inspection.Disposition == MediaUploadDisposition.TranscodeToMp3)
                {
                    finalFile = await CreatePlaybackCopyAsync(
                        workspace, stagingPath, target, inspection.MediaInfo, cancellationToken).ConfigureAwait(false);
                    finalFile = finalFile with { RetainedSourceInfo = inspection.MediaInfo };
                    retainedPath = finalFile.RetainedSourcePath!;
                    File.Move(stagingPath, retainedPath);
                }
                else
                {
                    if (inspection.Disposition != MediaUploadDisposition.KeepAsWav)
                    {
                        await workspace.RunJobAsync(AudioJobKind.Processing, ct =>
                            MediaProbe.VerifyAudioDurationAsync(stagingPath, inspection.MediaInfo.Duration,
                                workspace.Limits.MaxTrackDuration, ct), cancellationToken).ConfigureAwait(false);
                    }

                    File.Move(stagingPath, promotedPath);
                    finalFile = BuildValidatedFile(workspace, target, inspection.MediaInfo);
                }

                // Reference before release: add to library while nameReservation still protects the file.
                var registered = workspace.AudioService.AddTrack(finalFile);
                workspace.MarkActive();
                return registered;
            }
            catch
            {
                var removedOutput = StorageFileHelper.TryDeleteFile(promotedPath);
                var removedSource = StorageFileHelper.TryDeleteFile(retainedPath);
                if (removedOutput || removedSource)
                {
                    workspace.NotifyStorageChanged();
                }

                throw;
            }
            finally
            {
                if (StorageFileHelper.TryDeleteFile(stagingPath))
                {
                    workspace.NotifyStorageChanged();
                }
            }
        }
    }

    private static async Task<AudioFile> CreatePlaybackCopyAsync(
        IUserWorkspace workspace,
        string stagingPath,
        AudioFile targetFile,
        AudioMediaInfo sourceInfo,
        CancellationToken cancellationToken)
    {
        var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);
        workspace.EnsureSpaceAvailable(estimatedMp3Bytes);

        // Cap transcoding just beyond the allowed >5% duration deviation (and MaxTrackDuration)
        // so forged container headers fail fast instead of burning full MaxTrackDuration CPU.
        var deviationCapSeconds = Math.Min(
            workspace.Limits.MaxTrackDuration.TotalSeconds + 1.0,
            sourceInfo.Duration.TotalSeconds * (1.0 + MediaProbe.MaxDurationDeviationRatio)
            + MediaProbe.MinDurationToleranceSeconds + 0.5);
        var transcodeOptions = new AudioProcessingOptions(
            MaxOutputDuration: TimeSpan.FromSeconds(Math.Max(0.5, deviationCapSeconds)),
            MaxOutputBytes: workspace.QuotaBytes,
            KnownSourceInfo: sourceInfo,
            Cover: targetFile.Cover);

        await workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
        {
            using var byteReservation = ReserveTranscode(out var options);
            await AudioProcessor.ConvertToMp3Async(
                stagingPath,
                targetFile.FullPath,
                AudioRanges.DefaultMp3BitrateKbps,
                channels: null,
                options,
                cancellationToken: ct).ConfigureAwait(false);

            // Both the native input and its playback copy count towards quota.
            byteReservation.ReleaseBytes();
            workspace.VerifyWithinQuota();
            return true;
        }, cancellationToken).ConfigureAwait(false);

        WriteReservation ReserveTranscode(out AudioProcessingOptions options)
        {
            options = transcodeOptions;
            if (targetFile.Cover is { } picture)
            {
                var withPicture = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3, cover: picture);
                try
                {
                    return workspace.ReserveWrite(withPicture);
                }
                catch (UserFacingException)
                {
                    // A thumbnail must not prevent an otherwise valid audio upload.
                    options = options with { Cover = null };
                }
            }

            return workspace.ReserveWrite(estimatedMp3Bytes);
        }

        // Post-job probe uses CancellationToken.None so completed transcodes are not orphaned (CORE-13).
        return await ValidateStoredFileAsync(workspace, targetFile, sourceInfo.Duration, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static async Task WriteUploadedFileWithReservationAsync(
        IUserWorkspace workspace,
        Stream contentStream,
        long declaredSizeBytes,
        string destinationPath,
        long maxUploadBytes,
        CancellationToken cancellationToken)
    {
        using var reservation = workspace.ReserveWrite(declaredSizeBytes);
        var maxAllowedBytes = Math.Min(maxUploadBytes, reservation.RemainingBytes);

        // Lazily create the workspace directory only after quota reservation succeeds.
        Directory.CreateDirectory(workspace.RootPath);

        await using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: CopyBufferSize,
            useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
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
                if (totalRead > maxAllowedBytes)
                {
                    if (maxAllowedBytes < maxUploadBytes)
                    {
                        throw UserFacingException.Quota(
                            workspace.CachedUsedBytes + totalRead,
                            workspace.QuotaBytes);
                    }

                    throw UserFacingException.UploadTooLarge(maxUploadBytes);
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
    }

    /// <summary>
    /// Rejects stored files that push the workspace over its quota, cannot be probed,
    /// or exceed the maximum track duration; records metadata otherwise.
    /// </summary>
    private static async Task<AudioFile> ValidateStoredFileAsync(
        IUserWorkspace workspace,
        AudioFile audioFile,
        TimeSpan expectedDuration,
        CancellationToken cancellationToken)
    {
        var info = await MediaProbe.ProbeOrThrowAsync(audioFile.FullPath, cancellationToken)
            .ConfigureAwait(false);

        if (MediaProbe.IsDurationDeviationExceeded(info.Duration, expectedDuration))
        {
            throw UserFacingException.UnreadableAudio();
        }

        return BuildValidatedFile(workspace, audioFile, info);
    }

    private static AudioFile BuildValidatedFile(IUserWorkspace workspace, AudioFile audioFile, AudioMediaInfo info)
    {
        var sizeBytes = new FileInfo(audioFile.FullPath).Length;
        workspace.VerifyWithinQuota();

        if (info.Duration > workspace.Limits.MaxTrackDuration)
        {
            throw UserFacingException.TrackTooLong(info.Duration, workspace.Limits.MaxTrackDuration);
        }

        return audioFile with
        {
            SizeBytes = sizeBytes,
            Duration = info.Duration,
            SampleRateHz = info.SampleRateHz,
            Channels = info.Channels
        };
    }
}
