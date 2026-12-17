using System.Diagnostics;
using FFMpegCore;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

public enum MediaUploadDisposition
{
    KeepAsMp3,
    KeepAsWav,
    TranscodeToMp3
}

public readonly record struct MediaInspectionResult(
    AudioMediaInfo MediaInfo,
    MediaUploadDisposition Disposition);

/// <summary>
/// Centralizes safe FFmpeg/FFProbe input arguments (protocol and demuxer whitelists)
/// and inspects untrusted media files by container/codec rather than filename extension.
/// </summary>
public static class MediaInspector
{
    public const string SafeInputArgs =
        "-protocol_whitelist file -format_whitelist mp3,wav,flac,ogg,mov,mp4,m4a,matroska,webm,aac,aiff,asf,wv,ape,amr";

    public static void ApplySafeInputArguments(FFMpegInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.WithCustomArgument(SafeInputArgs);
    }

    /// <summary>
    /// Probes an untrusted media file with <see cref="SafeInputArgs"/>, requiring a valid
    /// duration and at least one audio stream, and determines whether it can be kept as-is
    /// or must be transcoded to MP3.
    /// </summary>
    public static async Task<MediaInspectionResult> InspectAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        IMediaAnalysis mediaInfo;
        try
        {
            mediaInfo = await AnalyseAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"MediaInspector rejected '{path}': {ex.Message}");
            throw UserFacingException.UnreadableAudio();
        }

        if (!TryExtractMediaInfo(mediaInfo, out var audioInfo))
        {
            throw UserFacingException.UnreadableAudio();
        }

        var formatName = mediaInfo.Format.FormatName ?? string.Empty;
        var audioCodecName = mediaInfo.PrimaryAudioStream?.CodecName ?? string.Empty;
        var disposition = ResolveDisposition(formatName, audioCodecName);

        return new MediaInspectionResult(audioInfo, disposition);
    }

    internal static void ValidateExistingFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
        }
    }

    internal static IMediaAnalysis Analyse(string path) =>
        FFProbe.Analyse(path, customArguments: SafeInputArgs);

    internal static Task<IMediaAnalysis> AnalyseAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        FFProbe.AnalyseAsync(path, customArguments: SafeInputArgs, cancellationToken: cancellationToken);

    internal static bool TryExtractMediaInfo(IMediaAnalysis? mediaInfo, out AudioMediaInfo result)
    {
        var stream = mediaInfo?.PrimaryAudioStream;
        if (mediaInfo is not null && stream is not null && mediaInfo.Duration > TimeSpan.Zero)
        {
            result = new AudioMediaInfo(
                mediaInfo.Duration,
                stream.SampleRateHz ?? 0,
                stream.Channels ?? 0);
            return true;
        }

        result = default;
        return false;
    }

    private static MediaUploadDisposition ResolveDisposition(string formatName, string audioCodecName)
    {
        var formats = formatName.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (formats.Any(f => f.Equals("mp3", StringComparison.OrdinalIgnoreCase))
            && audioCodecName.Equals("mp3", StringComparison.OrdinalIgnoreCase))
        {
            return MediaUploadDisposition.KeepAsMp3;
        }

        if (formats.Any(f => f.Equals("wav", StringComparison.OrdinalIgnoreCase))
            && audioCodecName.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase))
        {
            return MediaUploadDisposition.KeepAsWav;
        }

        return MediaUploadDisposition.TranscodeToMp3;
    }
}
