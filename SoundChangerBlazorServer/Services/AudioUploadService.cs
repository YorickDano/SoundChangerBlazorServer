using Microsoft.AspNetCore.Components.Forms;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Handles the browser-only file upload and conversion flow. The resulting
/// <see cref="AudioFile"/> is registered with the core audio library by the page.
/// </summary>
public sealed class AudioUploadService
{
    private const long MaxUploadBytes = 256L * 1024 * 1024;

    private static readonly HashSet<string> DirectlySupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3" };

    private readonly AudioStorageOptions _storageOptions;

    public AudioUploadService(AudioStorageOptions storageOptions)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
    }

    public async Task<AudioFile> ReadAsync(InputFileChangeEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        var originalName = Path.GetFileName(e.File.Name);
        var title = Path.GetFileNameWithoutExtension(originalName);
        var extension = GetSafeExtension(originalName);

        var audioFile = new AudioFile
        {
            Title = title,
            Extension = extension,
            WWWRootPath = _storageOptions.RootPath,
            Size = e.File.Size,
            Created = true
        };

        if (DirectlySupportedExtensions.Contains(extension))
        {
            audioFile.FileName = MakeUniqueFileName(
                _storageOptions.RootPath,
                AudioFileName.Sanitize(title),
                extension);

            await SaveUploadedFileAsync(e, audioFile.FilePath).ConfigureAwait(false);
            audioFile.Size = new FileInfo(audioFile.FilePath).Length;
            return audioFile;
        }

        var sourcePath = Path.Combine(
            _storageOptions.RootPath,
            MakeUniqueFileName(_storageOptions.RootPath, AudioFileName.Sanitize(title), extension, ".mp3") + extension);
        var outputName = Path.GetFileNameWithoutExtension(sourcePath);

        audioFile.FileName = outputName;
        audioFile.Extension = ".mp3";

        try
        {
            await SaveUploadedFileAsync(e, sourcePath).ConfigureAwait(false);
            await AudioProcessor.ConvertToMp3Async(sourcePath, audioFile.FilePath)
                                .ConfigureAwait(false);
        }
        catch
        {
            if (File.Exists(audioFile.FilePath))
            {
                File.Delete(audioFile.FilePath);
            }

            throw;
        }
        finally
        {
            if (File.Exists(sourcePath))
            {
                File.Delete(sourcePath);
            }
        }

        audioFile.Size = new FileInfo(audioFile.FilePath).Length;
        return audioFile;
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

    private static string MakeUniqueFileName(string folder, string name, params string[] extensions)
    {
        var candidate = name;
        var suffix = 1;

        while (extensions.Any(extension => File.Exists(Path.Combine(folder, candidate + extension))))
        {
            candidate = $"{name}_{++suffix}";
        }

        return candidate;
    }

    private static async Task SaveUploadedFileAsync(InputFileChangeEventArgs e, string path)
    {
        await using var fileStream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        await e.File.OpenReadStream(maxAllowedSize: MaxUploadBytes)
               .CopyToAsync(fileStream)
               .ConfigureAwait(false);
    }
}
