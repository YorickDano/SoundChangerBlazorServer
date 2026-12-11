using System.IO;

namespace SoundChanger.Core.Models;

public class AudioFile
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string? VideoId { get; set; }
    public string? ImageUrl { get; set; }
    public string? Author { get; set; }
    public bool Created { get; set; }
    public string WWWRootPath { get; set; } = string.Empty;
    public double Tempo { get; set; } = 1;
    public double Pitch { get; set; } = 1;
    public double Rate { get; set; } = 1;
    public TimeSpan Duration { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public long Size { get; set; }
    public bool IsChanged { get; set; }

    public bool IsMp3 => string.Equals(Extension, ".mp3", StringComparison.OrdinalIgnoreCase);

    public string FilePath => Path.Combine(WWWRootPath, FileName + Extension);

    public string AudioPath => FileName + Extension;

    /// <summary>
    /// URL-safe path for the file, served through the tenant-isolated media endpoint.
    /// </summary>
    public string AudioUrl => "/media/" + Uri.EscapeDataString(AudioPath);

    public void CopyTo(AudioFile anotherAf)
    {
        anotherAf.FileName = FileName;
        anotherAf.Extension = Extension;
        anotherAf.WWWRootPath = WWWRootPath;
        anotherAf.Title = Title;
        anotherAf.Author = Author;
        anotherAf.ImageUrl = ImageUrl;
        anotherAf.VideoId = VideoId;
        anotherAf.Created = Created;
        anotherAf.Tempo = Tempo;
        anotherAf.Pitch = Pitch;
        anotherAf.Rate = Rate;
        anotherAf.Duration = Duration;
        anotherAf.SampleRate = SampleRate;
        anotherAf.Channels = Channels;
        anotherAf.Size = Size;
        anotherAf.IsChanged = IsChanged;
    }

    public static AudioFile Init(string fullPath) =>
        new()
        {
            FileName = Path.GetFileNameWithoutExtension(fullPath),
            Title = Path.GetFileNameWithoutExtension(fullPath),
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            Created = true
        };

    public static AudioFile Init(string fullPath, string wwwRootPath)
    {
        var audioFile = Init(fullPath);
        audioFile.WWWRootPath = wwwRootPath;
        return audioFile;
    }
}
