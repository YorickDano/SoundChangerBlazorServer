using SoundChanger.Core.Models;

namespace SoundChanger.Tests.Testing.Builders;

internal static class AudioFileBuilder
{
    public static AudioFile Metadata(
        string fileName = "song",
        string extension = ".wav",
        long size = 0,
        bool created = true,
        bool isChanged = false,
        string? videoId = null,
        string? title = null) =>
        new()
        {
            FileName = fileName,
            Extension = extension,
            Title = title ?? fileName,
            Size = size,
            Created = created,
            IsChanged = isChanged,
            VideoId = videoId
        };

    public static AudioFileChangeSettings WavChange(
        double tempo = 1.0,
        double pitch = 1.0,
        double volume = 1.0,
        double bass = 1.0,
        double quality = 1.0) =>
        new()
        {
            Tempo = tempo,
            Pitch = pitch,
            Volume = volume,
            Bass = bass,
            Quality = quality,
            OutputFormat = AudioOutputFormat.Wav
        };

    public static AudioCutSettings WavCut(
        double startSeconds,
        double endSeconds,
        AudioCutMode mode = AudioCutMode.KeepSelection,
        double fadeInSeconds = 0,
        double fadeOutSeconds = 0,
        double crossfadeSeconds = 0) =>
        new()
        {
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Mode = mode,
            FadeInSeconds = fadeInSeconds,
            FadeOutSeconds = fadeOutSeconds,
            CrossfadeSeconds = crossfadeSeconds,
            OutputFormat = AudioOutputFormat.Wav
        };
}
