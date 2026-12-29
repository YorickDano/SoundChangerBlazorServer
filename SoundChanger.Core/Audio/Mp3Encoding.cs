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
    private const string Id3FrontCover = """-metadata:s:v:0 comment="Cover (front)" -id3v2_version 3""";

    public string BuildOutputArgs(bool includeCover) =>
        FormatOutputArgs(
            BuildStreamArgs(includeCover),
            Channels,
            SampleRateHz,
            string.Create(CultureInfo.InvariantCulture, $"-b:a {BitrateKbps}k"),
            MaxDuration,
            MaxBytes);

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

    private string BuildStreamArgs(bool includeCover)
    {
        if (includeCover)
        {
            return $"-sn -dn {FirstAudioStream} {CoverStream} {CopyAttachedPicture} {Id3FrontCover}";
        }

        return MapFirstAudio ? $"-vn -sn -dn {FirstAudioStream}" : "-vn -sn -dn";
    }
}
