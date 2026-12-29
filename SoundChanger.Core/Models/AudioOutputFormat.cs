namespace SoundChanger.Core.Models;

public enum AudioOutputFormat
{
    Mp3,
    Wav,
    Flac,
    Opus,
    M4a
}

public static class AudioOutputFormatExtensions
{
    public static IReadOnlyList<AudioOutputFormat> AllFormats { get; } =
    [
        AudioOutputFormat.Mp3,
        AudioOutputFormat.Wav,
        AudioOutputFormat.Flac,
        AudioOutputFormat.Opus,
        AudioOutputFormat.M4a
    ];

    public static string GetExtension(this AudioOutputFormat format) => format switch
    {
        AudioOutputFormat.Mp3 => ".mp3",
        AudioOutputFormat.Wav => ".wav",
        AudioOutputFormat.Flac => ".flac",
        AudioOutputFormat.Opus => ".opus",
        AudioOutputFormat.M4a => ".m4a",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.")
    };

    public static bool IsLossy(this AudioOutputFormat format) =>
        format is AudioOutputFormat.Mp3 or AudioOutputFormat.Opus or AudioOutputFormat.M4a;

    public static string GetDisplayLabel(this AudioOutputFormat format) => format switch
    {
        AudioOutputFormat.Mp3 => "MP3",
        AudioOutputFormat.Wav => "WAV",
        AudioOutputFormat.Flac => "FLAC",
        AudioOutputFormat.Opus => "Opus",
        AudioOutputFormat.M4a => "M4A",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.")
    };

    public static string GetOptionLabel(this AudioOutputFormat format) => format switch
    {
        AudioOutputFormat.Mp3 => "MP3 · compact",
        AudioOutputFormat.Wav => "WAV · lossless",
        AudioOutputFormat.Flac => "FLAC · lossless",
        AudioOutputFormat.Opus => "Opus · compact",
        AudioOutputFormat.M4a => "M4A · AAC",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.")
    };

    public static string GetFileTag(this AudioOutputFormat format) => format.GetExtension()[1..];

    public static bool TryFromExtension(string? extension, out AudioOutputFormat format)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            format = default;
            return false;
        }

        switch (extension.Trim().ToLowerInvariant())
        {
            case ".mp3":
                format = AudioOutputFormat.Mp3;
                return true;
            case ".wav":
                format = AudioOutputFormat.Wav;
                return true;
            case ".flac":
                format = AudioOutputFormat.Flac;
                return true;
            case ".opus":
                format = AudioOutputFormat.Opus;
                return true;
            case ".m4a":
                format = AudioOutputFormat.M4a;
                return true;
            default:
                format = default;
                return false;
        }
    }
}
