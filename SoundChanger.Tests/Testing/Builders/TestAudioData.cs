using SoundChanger.Core.Models;

namespace SoundChanger.Tests.Testing.Builders;

internal static class TestAudioData
{
    public static AudioFile Metadata(
        string fileNameWithoutExtension = "song",
        string extension = ".wav",
        long sizeBytes = 0,
        bool isProcessed = false,
        string? videoId = null,
        string? title = null,
        AudioFileKind? kind = null) =>
        new()
        {
            FileNameWithoutExtension = fileNameWithoutExtension,
            Extension = extension,
            Title = title ?? fileNameWithoutExtension,
            SizeBytes = sizeBytes,
            Kind = kind ?? (isProcessed ? AudioFileKind.Effect : AudioFileKind.Original),
            VideoId = videoId
        };

    public static AudioEffectsSettings WavEffects(
        double tempo = 1.0,
        double pitch = 1.0,
        double volume = 1.0,
        double bassGainDb = 0.0,
        double quality = 1.0) =>
        new()
        {
            Tempo = tempo,
            Pitch = pitch,
            Volume = volume,
            BassGainDb = bassGainDb,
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

    public static AudioCutSettings Mp3Cut(
        double startSeconds,
        double endSeconds,
        AudioCutMode mode = AudioCutMode.KeepSelection,
        double fadeInSeconds = 0,
        double fadeOutSeconds = 0,
        double crossfadeSeconds = 0,
        int bitrateKbps = 128) =>
        new()
        {
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Mode = mode,
            FadeInSeconds = fadeInSeconds,
            FadeOutSeconds = fadeOutSeconds,
            CrossfadeSeconds = crossfadeSeconds,
            OutputFormat = AudioOutputFormat.Mp3,
            Mp3BitrateKbps = bitrateKbps
        };
}
