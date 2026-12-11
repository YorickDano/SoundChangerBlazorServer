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
        // OpenReadStream(maxAllowedSize) enforces the real byte count.
        var maxUploadBytes = _workspace.Limits.MaxUploadBytes;
        if (file.Size > maxUploadBytes)
        {
            throw AudioLimitExceededException.UploadTooLarge(maxUploadBytes);
        }

        _workspace.EnsureCapacity(file.Size);
        var remainingBytes = Math.Max(0, _workspace.QuotaBytes - _workspace.GetUsedBytes());
        var maxAllowedBytes = Math.Min(maxUploadBytes, remainingBytes);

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
                await ValidateStoredFileAsync(audioFile, cancellationToken).ConfigureAwait(false);
                _workspace.Touch();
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
            await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                await AudioProcessor.ConvertToMp3Async(
                    sourcePath,
                    audioFile.FilePath,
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

        _workspace.Touch();
        return audioFile;
    }

    /// <summary>
    /// Rejects stored files that push the workspace over its quota or exceed the
    /// maximum track duration, deleting them; records size and duration otherwise.
    /// </summary>
    private async Task ValidateStoredFileAsync(AudioFile audioFile, CancellationToken cancellationToken)
    {
        try
        {
            audioFile.Size = new FileInfo(audioFile.FilePath).Length;
            _workspace.EnsureCapacity(0);

            var duration = await Task.Run(() => TryGetDuration(audioFile.FilePath), cancellationToken)
                .ConfigureAwait(false);
            if (duration > _workspace.Limits.MaxTrackDuration)
            {
                throw AudioLimitExceededException.TrackTooLong(duration, _workspace.Limits.MaxTrackDuration);
            }

            audioFile.Duration = duration;
        }
        catch
        {
            TryDelete(audioFile.FilePath);
            throw;
        }
    }

    private TimeSpan TryGetDuration(string path)
    {
        try
        {
            return AudioProcessor.GetDuration(path);
        }
        catch (Exception ex)
        {
            // Unreadable files are rejected later by the processing pipeline.
            _logger.LogDebug(ex, "Could not probe duration of uploaded file '{FilePath}'.", path);
            return TimeSpan.Zero;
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
