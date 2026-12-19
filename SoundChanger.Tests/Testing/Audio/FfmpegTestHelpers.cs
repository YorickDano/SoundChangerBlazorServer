using FFMpegCore;
using SoundChanger.Core.Audio;
using SoundChanger.Infrastructure.Options;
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
        var missing = ExternalToolsStartupCheck.FindMissingToolsAsync(new ExternalToolsOptions())
            .GetAwaiter()
            .GetResult();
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

    public static async Task<string> CreateEncodedWavFromWaveAsync(
        string directory,
        string fileName,
        string audioCodec,
        double seconds,
        CancellationToken cancellationToken)
    {
        var wavPath = AudioTestFiles.WriteWave(directory, "source-pcm.wav", seconds: seconds);
        var encodedPath = Path.Combine(directory, fileName);
        var encoded = await FFMpegArguments
            .FromFileInput(wavPath)
            .OutputToFile(encodedPath, overwrite: true, o => o.WithAudioCodec(audioCodec).ForceFormat("wav"))
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken);
        Assert.True(encoded.Success);
        return encodedPath;
    }

    /// <summary>
    /// Patches the Xing/Info frame count header inside an MP3 payload to simulate a forged
    /// header claiming a much shorter duration than the real audio frames.
    /// </summary>
    public static bool TryForgeXingFrameCount(byte[] mp3Bytes, uint claimedFrames)
    {
        ReadOnlySpan<byte> xingTag = "Xing"u8;
        ReadOnlySpan<byte> infoTag = "Info"u8;

        var offset = mp3Bytes.AsSpan().IndexOf(xingTag);
        if (offset < 0)
        {
            offset = mp3Bytes.AsSpan().IndexOf(infoTag);
        }

        if (offset < 0 || offset + 12 > mp3Bytes.Length)
        {
            return false;
        }

        var flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mp3Bytes.AsSpan(offset + 4, 4));
        if ((flags & 0x01u) == 0)
        {
            return false;
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(
            mp3Bytes.AsSpan(offset + 8, 4),
            claimedFrames);
        return true;
    }

    public static HashSet<string> SnapshotSoundChangerTempWavs() =>
        Directory.GetFiles(Path.GetTempPath(), "soundchanger-*.wav")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static void AssertNoNewTempWavs(HashSet<string> before)
    {
        var created = Directory.GetFiles(Path.GetTempPath(), "soundchanger-*.wav")
            .Where(path => !before.Contains(path))
            .ToList();
        Assert.Empty(created);
    }
}
