namespace SoundChanger.Core.Models;

public sealed class AudioFile
{
    public int Id { get; set; }
    public string FileNameWithoutExtension { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string? VideoId { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Author { get; set; }
    public string DirectoryPath { get; set; } = string.Empty;
    public double Tempo { get; set; } = 1;
    public double Pitch { get; set; } = 1;
    public TimeSpan Duration { get; set; }
    public int SampleRateHz { get; set; }
    public int Channels { get; set; }
    public long SizeBytes { get; set; }
    public bool IsProcessed { get; set; }

    public bool IsMp3 => string.Equals(Extension, ".mp3", StringComparison.OrdinalIgnoreCase);

    public string FileName => FileNameWithoutExtension + Extension;

    public string FullPath => Path.Combine(DirectoryPath, FileName);

    /// <summary>
    /// URL-safe path for the file, served through the tenant-isolated media endpoint.
    /// </summary>
    public string AudioUrl => "/media/" + Uri.EscapeDataString(FileName);

    public AudioFile Clone() =>
        new()
        {
            FileNameWithoutExtension = FileNameWithoutExtension,
            Extension = Extension,
            DirectoryPath = DirectoryPath,
            Title = Title,
            Author = Author,
            ThumbnailUrl = ThumbnailUrl,
            VideoId = VideoId,
            Tempo = Tempo,
            Pitch = Pitch,
            Duration = Duration,
            SampleRateHz = SampleRateHz,
            Channels = Channels,
            SizeBytes = SizeBytes,
            IsProcessed = IsProcessed
        };

    public static AudioFile FromFilePath(string fullPath, string? directoryPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        var fileStem = Path.GetFileNameWithoutExtension(fullPath);
        return new AudioFile
        {
            FileNameWithoutExtension = fileStem,
            Title = fileStem,
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            DirectoryPath = directoryPath ?? Path.GetDirectoryName(fullPath) ?? string.Empty
        };
    }
}
