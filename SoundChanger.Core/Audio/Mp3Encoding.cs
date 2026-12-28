using System.Globalization;

namespace SoundChanger.Core.Audio;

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

    public string BuildOutputArgs(bool includeCover)
    {
        var streams = BuildStreamArgs(includeCover);
        var rate = SampleRateHz is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"-ar {SampleRateHz.Value} ")
            : string.Empty;
        // Allow for LAME frame rounding and padding without truncating valid clips.
        var durationCapSeconds = Math.Max(1.0, MaxDuration.TotalSeconds + MediaProbe.FfmpegCapMarginSeconds);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{streams} -ac {Channels} {rate}-b:a {BitrateKbps}k -t {durationCapSeconds:0.###} -fs {MaxBytes}");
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
