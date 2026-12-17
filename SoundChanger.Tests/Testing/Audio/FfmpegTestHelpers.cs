using FFMpegCore;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Options;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Testing.Audio;

/// <summary>
/// Shared FFmpeg/FFProbe availability guard and media fixture helpers for tests.
/// </summary>
internal static class FfmpegTestHelpers
{
    public const string SampleHlsPlaylist =
        """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXTINF:1.0,
        http://127.0.0.1:9999/internal-secret
        #EXT-X-ENDLIST
        """;

    public static string BuildFfconcatPayload(string target) =>
        $"ffconcat version 1.0\nfile '{target}'\n";

    public static void SkipIfMissing()
    {
        var missing = ExternalToolsStartupCheck.FindMissingTools(new ExternalToolsOptions());
        if (missing.Contains("ffmpeg") || missing.Contains("ffprobe"))
        {
            Assert.Skip("ffmpeg/ffprobe are not available on PATH in this environment.");
        }
    }

    public static async Task<string> CreateVideoOnlyMp4Async(string outputPath, CancellationToken cancellationToken)
    {
        var created = await FFMpegArguments
            .FromFileInput("color=c=black:s=16x16:d=0.5", verifyExists: false, o => o.WithCustomArgument("-f lavfi"))
            .OutputToFile(outputPath, overwrite: true, o => o.DisableAudio().WithCustomArgument("-c:v mpeg4"))
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken);
        Assert.True(created.Success);
        return outputPath;
    }

    public static async Task<string> CreateFlacFromWaveAsync(
        string directory,
        string fileName,
        double seconds,
        CancellationToken cancellationToken)
    {
        var wavPath = AudioTestFiles.WriteWave(directory, "source.wav", seconds: seconds);
        var flacPath = Path.Combine(directory, fileName);
        var encoded = await FFMpegArguments
            .FromFileInput(wavPath)
            .OutputToFile(flacPath, overwrite: true, o => o.WithAudioCodec("flac").ForceFormat("flac"))
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken);
        Assert.True(encoded.Success);
        return flacPath;
    }

    public static async Task<string> CreateMp3FromWaveAsync(
        string directory,
        string fileName,
        double seconds,
        CancellationToken cancellationToken)
    {
        var wavPath = AudioTestFiles.WriteWave(directory, "source.wav", seconds: seconds);
        var mp3Path = Path.Combine(directory, fileName);
        await AudioProcessor.ConvertToMp3Async(wavPath, mp3Path, bitrateKbps: 128, cancellationToken: cancellationToken);
        return mp3Path;
    }
}
