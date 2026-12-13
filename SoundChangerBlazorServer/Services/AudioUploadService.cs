using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Handles the browser-only file upload and conversion flow scoped to a single
/// user or guest workspace. The resulting <see cref="AudioFile"/> is registered
/// with the workspace's <see cref="SoundChanger.Core.Services.Interfaces.IAudioService"/> by the page.
/// </summary>
public sealed class AudioUploadService
{
    private static readonly HashSet<string> DirectlySupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3" };

    private readonly IUserWorkspace _workspace;
    private readonly ILogger<AudioUploadService> _logger;

    public AudioUploadService(
        IUserWorkspace workspace,
        ILogger<AudioUploadService>? logger = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _logger = logger ?? NullLogger<AudioUploadService>.Instance;
    }

    public Task<AudioFile> ReadAsync(InputFileChangeEventArgs e, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(e);

        return ReadAsync(e.File, cancellationToken);
    }

    public async Task<AudioFile> ReadAsync(IBrowserFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        // The browser-declared size is checked up front for a friendly error;
        // ReserveSpace prevents concurrent uploads from racing past the quota,
        // and OpenReadStream(maxAllowedSize) enforces the real byte count.
        var maxUploadBytes = _workspace.Limits.MaxUploadBytes;
        if (file.Size > maxUploadBytes)
        {
            throw AudioLimitExceededException.UploadTooLarge(maxUploadBytes);
        }

        using var reservation = _workspace.ReserveSpace(file.Size);
        var maxAllowedBytes = Math.Min(maxUploadBytes, reservation.RemainingBytes);

        Directory.CreateDirectory(_workspace.RootPath);

        var originalName = Path.GetFileName(file.Name);
        var title = Path.GetFileNameWithoutExtension(originalName);
        var extension = GetSafeExtension(originalName);

        var audioFile = new AudioFile
        {
            Title = title,
            Extension = extension,
            WWWRootPath = _workspace.RootPath,
            Size = file.Size,
            Created = true
        };

        if (DirectlySupportedExtensions.Contains(extension))
        {
            var uniqueName = _workspace.ReserveUniqueFileName(
                AudioFileName.Sanitize(title),
                isPathInUse: null,
                extension);
            audioFile.FileName = uniqueName;

            try
            {
                await SaveUploadedFileAsync(file, audioFile.FilePath, maxAllowedBytes, cancellationToken).ConfigureAwait(false);
                // Release the in-flight reservation before VerifyWithinQuota counts the written file on disk.
                reservation.Dispose();

                await ValidateStoredFileAsync(audioFile, cancellationToken).ConfigureAwait(false);
                _workspace.MarkActive();
                _workspace.NotifyStorageChanged();
                return audioFile;
            }
            catch
            {
                TryDelete(audioFile.FilePath);
                throw;
            }
            finally
            {
                _workspace.ReleaseReservedPaths(audioFile.FilePath);
            }
        }

        var sourceExtension = string.IsNullOrEmpty(extension) ? ".upload" : extension;
        var uniqueBaseName = _workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(title),
            isPathInUse: null,
            sourceExtension,
            ".mp3");
        var sourcePath = Path.Combine(_workspace.RootPath, uniqueBaseName + sourceExtension);

        audioFile.FileName = uniqueBaseName;
        audioFile.Extension = ".mp3";

        try
        {
            await SaveUploadedFileAsync(file, sourcePath, maxAllowedBytes, cancellationToken).ConfigureAwait(false);
            reservation.Dispose();

            // Probe duration and verify projected MP3 quota BEFORE queueing FFmpeg so
            // long or unreadable uploads never wait in line or burn CPU.
            var sourceInfo = await AudioProcessor.ProbeAudioInfoOrThrowAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            if (sourceInfo.Duration > _workspace.Limits.MaxTrackDuration)
            {
                throw AudioLimitExceededException.TrackTooLong(sourceInfo.Duration, _workspace.Limits.MaxTrackDuration);
            }

            var sourceBytes = new FileInfo(sourcePath).Length;
            var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);
            var netAdditionalBytes = Math.Max(0, estimatedMp3Bytes - sourceBytes);
            _workspace.EnsureSpaceAvailable(netAdditionalBytes);

            await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace.EnsureSpaceAvailable(netAdditionalBytes);
                await AudioProcessor.ConvertToMp3Async(
                    sourcePath,
                    audioFile.FilePath,
                    AudioProcessor.DefaultMp3Bitrate,
                    sourceInfo.Channels > 0 ? sourceInfo.Channels : null,
                    cancellationToken: ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            // Drop the original first so the quota check counts only the stored MP3.
            TryDelete(sourcePath);
            await ValidateStoredFileAsync(audioFile, cancellationToken).ConfigureAwait(false);
        }
        catch (UserFacingException)
        {
            TryDelete(audioFile.FilePath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process uploaded audio file '{FileName}'.", originalName);
            TryDelete(audioFile.FilePath);
            throw;
        }
        finally
        {
            TryDelete(sourcePath);
            _workspace.ReleaseReservedPaths(sourcePath, audioFile.FilePath);
        }

        _workspace.MarkActive();
        _workspace.NotifyStorageChanged();
        return audioFile;
    }

    /// <summary>
    /// Rejects stored files that push the workspace over its quota, cannot be probed,
    /// or exceed the maximum track duration, deleting them; records metadata otherwise.
    /// </summary>
    private async Task ValidateStoredFileAsync(AudioFile audioFile, CancellationToken cancellationToken)
    {
        try
        {
            audioFile.Size = new FileInfo(audioFile.FilePath).Length;
            _workspace.VerifyWithinQuota();

            var info = await AudioProcessor.ProbeAudioInfoOrThrowAsync(audioFile.FilePath, cancellationToken).ConfigureAwait(false);
            if (info.Duration > _workspace.Limits.MaxTrackDuration)
            {
                throw AudioLimitExceededException.TrackTooLong(info.Duration, _workspace.Limits.MaxTrackDuration);
            }

            audioFile.Duration = info.Duration;
            audioFile.SampleRate = info.SampleRate;
            audioFile.Channels = info.Channels;
        }
        catch
        {
            TryDelete(audioFile.FilePath);
            throw;
        }
    }

    private static string GetSafeExtension(string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        if (extension.Length is 0 or > 10
            || extension.Any(c => Path.GetInvalidFileNameChars().Contains(c)))
        {
            return string.Empty;
        }

        return extension;
    }

    private static async Task SaveUploadedFileAsync(
        IBrowserFile file,
        string path,
        long maxAllowedBytes,
        CancellationToken cancellationToken)
    {
        await using var uploadStream = file.OpenReadStream(maxAllowedSize: maxAllowedBytes);
        await using var fileStream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        await uploadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Could not remove temporary upload file '{FilePath}'.", path);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "Permission denied while removing temporary upload file '{FilePath}'.", path);
        }
    }
}
