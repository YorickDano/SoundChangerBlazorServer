using System.Collections.Immutable;
using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

public sealed record AudioFile
{
    public int Id { get; init; }
    public string FileNameWithoutExtension { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Extension { get; init; } = string.Empty;
    public string? VideoId { get; init; }
    public string? ThumbnailUrl { get; init; }
    public CoverArt? Cover { get; init; }
    public string? ArtworkUrl => Cover is { } cover ? "/media/covers/" + cover.Id : ThumbnailUrl;
    public string? Author { get; init; }
    public string DirectoryPath { get; init; } = string.Empty;
    public AudioFileKind Kind { get; init; } = AudioFileKind.Original;
    public int? ParentId { get; init; }
    // Unlike workspace-local track IDs, this survives guest adoption and file renames.
    internal Guid SourceId { get; init; }
    internal ImmutableList<AudioEdit> Edits { get; init; } = [];
    public double Tempo { get; init; } = AudioRanges.DefaultTempo;
    public double Pitch { get; init; } = AudioRanges.DefaultPitch;
    /// <summary>For formats requiring a browser playback copy, keep the native input private.</summary>
    public const string RetainedSourceExtension = ".source";
    public AudioMediaInfo? RetainedSourceInfo { get; init; }
    public string? RetainedSourcePath => RetainedSourceInfo is null
        ? null
        : Path.Combine(DirectoryPath, FileNameWithoutExtension + RetainedSourceExtension);

    public TimeSpan Duration { get; init; }
    public int SampleRateHz { get; init; }
    public int Channels { get; init; }
    /// <summary>Size of the playback file shown in Studio and Cutter.</summary>
    public long SizeBytes { get; init; }
    internal long RetainedSourceSizeBytes { get; init; }
    internal long StorageBytes => Math.Max(0, SizeBytes) + Math.Max(0, RetainedSourceSizeBytes);
    public DateTimeOffset CreatedAt { get; init; }

    public bool IsProcessed => Kind != AudioFileKind.Original;

    public bool IsMp3 => string.Equals(Extension, ".mp3", StringComparison.OrdinalIgnoreCase);

    public string FormatLabel => Extension.TrimStart('.').ToUpperInvariant();

    public string FileName => FileNameWithoutExtension + Extension;

    public string FullPath => Path.Combine(DirectoryPath, FileName);

    /// <summary>
    /// URL-safe path for the file, served through the tenant-isolated media endpoint.
    /// </summary>
    public string AudioUrl => "/media/" + Uri.EscapeDataString(FileName);

    /// <summary>
    /// URL-safe path for the server-extracted waveform peaks payload.
    /// </summary>
    public string PeaksUrl => AudioUrl + "/peaks";

    public AudioMediaInfo MediaInfo => new(Duration, SampleRateHz, Channels);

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
