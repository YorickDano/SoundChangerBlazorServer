using System.Globalization;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

internal readonly record struct EncodedOutputSpec(
    AudioOutputFormat Format,
    int BitrateKbps,
    int Channels,
    int? SampleRateHz,
    TimeSpan MaxDuration,
    long MaxBytes);

internal readonly record struct Mp3Encoding(
    int BitrateKbps,
    int Channels,
    int? SampleRateHz,
    TimeSpan MaxDuration,
    long MaxBytes,
    bool MapFirstAudio)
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
            BuildStreamArgs(AudioOutputFormat.Mp3, includeCover, metadataInputIndex, MapFirstAudio),
            Channels,
            SampleRateHz,
            string.Create(CultureInfo.InvariantCulture, $"-b:a {BitrateKbps}k"),
            MaxDuration,
            MaxBytes);

    /// <summary>
    /// Formats stream mapping, attached picture disposition, and FFMETADATA mapping arguments
    /// across MP3, M4A, FLAC, and Opus outputs.
    /// </summary>
    internal static string BuildStreamArgs(
        AudioOutputFormat format,
        bool includeCover,
        int? metadataInputIndex,
        bool mapFirstAudio = false)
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

        return mapFirstAudio ? $"-vn -sn -dn {FirstAudioStream}" : "-vn -sn -dn";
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
        long maxBytes)
    {
        var rate = sampleRateHz is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"-ar {sampleRateHz.Value} ")
            : string.Empty;
        // Allow for frame rounding and padding without truncating valid clips.
        var durationCapSeconds = Math.Max(1.0, maxDuration.TotalSeconds + MediaProbe.FfmpegCapMarginSeconds);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{streams} -ac {channels} {rate}{codecArgs} -t {durationCapSeconds:0.###} -fs {maxBytes}");
    }
}
