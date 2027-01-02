using SoundChanger.Core.Models;

namespace SoundChanger.Core.Jobs;

public enum AudioJobOperation
{
    YoutubeDownload,
    ApplyEffects,
    Cut,
    ConvertToMp3
}

public enum AudioJobStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled
}

public static class AudioJobStages
{
    public const string FetchingMetadata = "Fetching metadata";
    public const string Downloading = "Downloading";
    public const string ConvertingToMp3 = "Converting to MP3";
    public const string Finalizing = "Finalizing";
    public const string MeasuringLoudness = "Measuring loudness";
    public const string RenderingWav = "Rendering WAV";
    public const string CuttingWav = "Cutting WAV";
    public const string EncodingMp3 = "Encoding MP3";
    public const string EncodingFlac = "Encoding FLAC";
    public const string EncodingOpus = "Encoding Opus";
    public const string EncodingM4a = "Encoding M4A";

    public static string ForEncoding(AudioOutputFormat format) => format switch
    {
        AudioOutputFormat.Mp3 => EncodingMp3,
        AudioOutputFormat.Flac => EncodingFlac,
        AudioOutputFormat.Opus => EncodingOpus,
        AudioOutputFormat.M4a => EncodingM4a,
        _ => RenderingWav
    };
}

public readonly record struct AudioJobProgress(
    double? Percent,
    TimeSpan? Eta = null,
    string? Stage = null);

public sealed record AudioJobSnapshot(
    Guid Id,
    AudioJobKind Lane,
    AudioJobOperation Operation,
    string Title,
    string? Summary,
    AudioJobStatus Status,
    bool IsWaitingForGlobalSlot,
    double? Percent,
    TimeSpan? Eta,
    string? Stage,
    string? SourceVideoId,
    int? SourceTrackId,
    int? ResultTrackId,
    string? ResultFileName,
    string? ResultDownloadUrl,
    string? ErrorMessage,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? FinishedUtc)
{
    public bool IsActive => Status is AudioJobStatus.Queued or AudioJobStatus.Running;

    public bool IsTerminal => Status is AudioJobStatus.Completed or AudioJobStatus.Failed or AudioJobStatus.Cancelled;
}

public sealed record AudioJobHandle(
    Guid Id,
    AudioJobSnapshot Snapshot,
    Task<AudioJobSnapshot> Completion);
