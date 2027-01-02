using System.Globalization;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

internal readonly record struct EncodedOutputSpec(
    AudioOutputFormat Format,
    int BitrateKbps,
    int Channels,
    int? SampleRateHz,
    TimeSpan MaxDuration,
    long MaxBytes,
    string? AudioFilter = null);

internal enum Mp3Input
{
    PcmPipe,
    File,
    FileWithAudioStreamTags
}

internal readonly record struct Mp3Encoding(
    int BitrateKbps,
    int Channels,
    int? SampleRateHz,
    TimeSpan MaxDuration,
    long MaxBytes,
    Mp3Input Input,
    string? AudioFilter = null)
{
    public const string CoverInputArgs = "-protocol_whitelist file -f jpeg_pipe -codec_whitelist mjpeg";

    // Input 0 is the source file or PCM pipe. Input 1, when present, is our sanitized JPEG.
    private const string FirstAudioStream = "-map 0:a:0";
    private const string CoverStream = "-map 1:v:0";
    private const string CopyAttachedPicture = "-c:v copy -disposition:v:0 attached_pic";
    private const string FrontCoverComment = """-metadata:s:v:0 comment="Cover (front)" """;
    private const string Id3v2Version3 = "-id3v2_version 3";

    public string BuildOutputArgs(bool includeCover, int? metadataInputIndex = null) =>
        FormatOutputArgs(
            BuildStreamArgs(AudioOutputFormat.Mp3, includeCover, metadataInputIndex, Input),
            Channels,
            SampleRateHz,
            string.Create(CultureInfo.InvariantCulture, $"-b:a {BitrateKbps}k"),
            MaxDuration,
            MaxBytes,
            AudioFilter);

    /// <summary>
    /// Formats stream mapping, attached picture disposition, and FFMETADATA mapping arguments
    /// across MP3, M4A, FLAC, and Opus outputs.
    /// </summary>
    internal static string BuildStreamArgs(
        AudioOutputFormat format,
        bool includeCover,
        int? metadataInputIndex,
        Mp3Input input = Mp3Input.PcmPipe)
    {
        if (format == AudioOutputFormat.Opus)
        {
            return metadataInputIndex is { } opusMetaIdx
                ? string.Create(CultureInfo.InvariantCulture, $"-vn -sn -dn {FirstAudioStream} -map_metadata:s:a:0 {opusMetaIdx}:g")
                : "-vn -sn -dn";
        }

        var metaArg = metadataInputIndex is { } idx
            ? string.Create(CultureInfo.InvariantCulture, $" -map_metadata {idx}")
            : string.Empty;

        // The first mapping wins for each tag. Fill gaps in the app's tags from the file,
        // including stream-level tags only for containers that store music metadata there.
        if (format == AudioOutputFormat.Mp3)
        {
            metaArg += input switch
            {
                Mp3Input.FileWithAudioStreamTags => " -map_metadata 0 -map_metadata:g 0:s:a:0",
                Mp3Input.File when metadataInputIndex.HasValue => " -map_metadata 0",
                _ => string.Empty
            };
        }

        if (includeCover)
        {
            var coverMeta = format switch
            {
                AudioOutputFormat.Mp3 => $" {FrontCoverComment}{Id3v2Version3}",
                AudioOutputFormat.Flac => $" {FrontCoverComment.TrimEnd()}",
                _ => string.Empty
            };
            return $"-sn -dn {FirstAudioStream} {CoverStream}{metaArg} {CopyAttachedPicture}{coverMeta}";
        }

        if (metadataInputIndex.HasValue)
        {
            var id3Suffix = format == AudioOutputFormat.Mp3 ? $" {Id3v2Version3}" : string.Empty;
            return $"-vn -sn -dn {FirstAudioStream}{metaArg}{id3Suffix}";
        }

        return input != Mp3Input.PcmPipe ? $"-vn -sn -dn {FirstAudioStream}{metaArg}" : "-vn -sn -dn";
    }

    /// <summary>
    /// Formats shared FFmpeg output hardening arguments (<c>-ac</c>, optional <c>-ar</c>,
    /// codec-specific flags, bounded <c>-t</c>, and <c>-fs</c>) across all encoded formats.
    /// </summary>
    internal static string FormatOutputArgs(
        string streams,
        int channels,
        int? sampleRateHz,
        string codecArgs,
        TimeSpan maxDuration,
        long maxBytes,
        string? audioFilter = null)
    {
        var filter = !string.IsNullOrEmpty(audioFilter) ? $"-af {audioFilter} " : string.Empty;
        var rate = sampleRateHz is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"-ar {sampleRateHz.Value} ")
            : string.Empty;
        var codecPart = string.IsNullOrEmpty(codecArgs) ? string.Empty : $"{codecArgs} ";
        // Allow for frame rounding and padding without truncating valid clips.
        var durationCapSeconds = Math.Max(1.0, maxDuration.TotalSeconds + MediaProbe.FfmpegCapMarginSeconds);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{streams} {filter}-ac {channels} {rate}{codecPart}-t {durationCapSeconds:0.###} -fs {maxBytes}");
    }
}
