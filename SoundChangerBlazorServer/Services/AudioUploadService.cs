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

    private readonly WaveformPeaksService? _waveformPeaks;

    public AudioUploadService(WaveformPeaksService? waveformPeaks = null)
    {
        _waveformPeaks = waveformPeaks;
    }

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
            StagingExtension,
            ".mp3",
            ".wav");

        var stagingPath = Path.Combine(workspace.RootPath, uniqueBaseName + StagingExtension);
        var mp3Path = Path.Combine(workspace.RootPath, uniqueBaseName + ".mp3");
        var wavPath = Path.Combine(workspace.RootPath, uniqueBaseName + ".wav");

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

                AudioFile finalFile;
                if (inspection.Disposition == MediaUploadDisposition.KeepAsMp3)
                {
                    // Verify the actual packet stream duration under the processing job lane
                    // so forged Xing/VBRI headers cannot smuggle decompression bombs or bypass
                    // concurrency/timeout limits.
                    await workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
                    {
                        await MediaProbe.VerifyMp3DurationAsync(
                            stagingPath,
                            inspection.MediaInfo.Duration,
                            workspace.Limits.MaxTrackDuration,
                            ct).ConfigureAwait(false);
                        return true;
                    }, cancellationToken).ConfigureAwait(false);

                    File.Move(stagingPath, mp3Path);
                    finalFile = BuildValidatedFile(workspace, baseFile with { Extension = ".mp3" }, inspection.MediaInfo);
                }
                else if (inspection.Disposition == MediaUploadDisposition.KeepAsWav)
                {
                    File.Move(stagingPath, wavPath);
                    finalFile = BuildValidatedFile(workspace, baseFile with { Extension = ".wav" }, inspection.MediaInfo);
                }
                else
                {
                    finalFile = await TranscodeStagingToMp3Async(
                        workspace,
                        stagingPath,
                        baseFile with { Extension = ".mp3" },
                        inspection.MediaInfo,
                        cancellationToken).ConfigureAwait(false);
                }

                // Reference before release: add to library while nameReservation still protects the file.
                var registered = workspace.AudioService.AddTrack(finalFile);
                workspace.MarkActive();
                _waveformPeaks?.ScheduleWarmup(registered.FullPath);
                return registered;
            }
            catch
            {
                CleanupOutputFiles(workspace, mp3Path, wavPath);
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

    private static async Task<AudioFile> TranscodeStagingToMp3Async(
        IUserWorkspace workspace,
        string stagingPath,
        AudioFile targetFile,
        AudioMediaInfo sourceInfo,
        CancellationToken cancellationToken)
    {
        var sourceBytes = new FileInfo(stagingPath).Length;
        var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);
        var netAdditionalBytes = Math.Max(0, estimatedMp3Bytes - sourceBytes);
        workspace.EnsureSpaceAvailable(netAdditionalBytes);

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

            // Drop the staging file and release upfront estimate before quota check.
            StorageFileHelper.TryDeleteFile(stagingPath);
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
                    return workspace.ReserveWrite(Math.Max(0, withPicture - sourceBytes));
                }
                catch (UserFacingException)
                {
                    // A thumbnail must not prevent an otherwise valid audio upload.
                    options = options with { Cover = null };
                }
            }

            return workspace.ReserveWrite(netAdditionalBytes);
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

    private static void CleanupOutputFiles(IUserWorkspace workspace, string mp3Path, string wavPath)
    {
        var deletedMp3 = StorageFileHelper.TryDeleteFile(mp3Path);
        var deletedWav = StorageFileHelper.TryDeleteFile(wavPath);
        if (deletedMp3 || deletedWav)
        {
            workspace.NotifyStorageChanged();
        }
    }
}
