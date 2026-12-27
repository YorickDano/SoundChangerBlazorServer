using Microsoft.Extensions.Logging;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

internal sealed class Mp3CoverFile : IDisposable
{
    private Mp3CoverFile(string path) => Path = path;

    public string Path { get; }

    public static Mp3CoverFile? TryCreate(CoverArt? cover, ILogger? logger = null)
    {
        if (cover is null)
        {
            return null;
        }

        string? path = null;
        try
        {
            var candidate = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sc-cover-{Guid.NewGuid():N}.jpg");
            using var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            path = candidate;
            stream.Write(cover.Jpeg.Span);
            return new Mp3CoverFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (path is not null)
            {
                StorageFileHelper.TryDeleteFile(path);
            }
            logger?.LogWarning("Skipped MP3 cover ({ExceptionType}).", ex.GetType().Name);
            return null;
        }
    }

    public void Dispose() => StorageFileHelper.TryDeleteFile(Path);
}
