using System.Diagnostics;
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
        var missing = ExternalToolsStartupCheck.CheckAsync(new ExternalToolsOptions())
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

    public static async Task<string> CreateAudioWithCoverArtAsync(
        string directory,
        string fileName,
        string audioCodec,
        string imageCodec,
        string? forceFormat,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var imageExtension = imageCodec switch
        {
            "png" => ".png",
            "mjpeg" => ".jpg",
            "bmp" => ".bmp",
            _ => throw new ArgumentOutOfRangeException(nameof(imageCodec), $"Unsupported cover art codec '{imageCodec}'.")
        };

        var coverPath = Path.Combine(directory, $"cover-{Guid.NewGuid():N}{imageExtension}");

        try
        {
            var coverCreated = await FFMpegArguments
                .FromFileInput("color=c=red:s=16x16", verifyExists: false, o => o.WithCustomArgument("-f lavfi"))
                .OutputToFile(coverPath, overwrite: true, o => o.WithCustomArgument("-frames:v 1"))
                .CancellableThrough(cancellationToken)
                .ProcessAsynchronously(cancellationToken: cancellationToken);
            Assert.True(coverCreated.Success);

            return await CreateAudioWithCoverArtFileAsync(
                directory,
                fileName,
                audioCodec,
                coverPath,
                forceFormat,
                cancellationToken);
        }
        finally
        {
            if (File.Exists(coverPath))
            {
                File.Delete(coverPath);
            }
        }
    }

    public static async Task<string> CreateAudioWithCoverArtFileAsync(
        string directory,
        string fileName,
        string audioCodec,
        string coverPath,
        string? forceFormat,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var outputPath = Path.Combine(directory, fileName);

        var customArgs = "-map 0:a -map 1:v -c:v copy -disposition:v attached_pic";
        if (string.Equals(audioCodec, "libmp3lame", StringComparison.OrdinalIgnoreCase))
        {
            customArgs += " -id3v2_version 3";
        }

        var muxed = await FFMpegArguments
            .FromFileInput("sine=d=1", verifyExists: false, o => o.WithCustomArgument("-f lavfi"))
            .AddFileInput(coverPath)
            .OutputToFile(outputPath, overwrite: true, o =>
            {
                o.WithAudioCodec(audioCodec).WithCustomArgument(customArgs);
                if (!string.IsNullOrWhiteSpace(forceFormat))
                {
                    o.ForceFormat(forceFormat);
                }
            })
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken);
        Assert.True(muxed.Success);

        await AssertHasAttachedPictureStreamAsync(outputPath, cancellationToken);
        return outputPath;
    }

    private static async Task AssertHasAttachedPictureStreamAsync(string path, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = GlobalFFOptions.GetFFProbeBinaryPath(GlobalFFOptions.Current),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-select_streams");
        startInfo.ArgumentList.Add("v");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("stream=codec_type,codec_name:stream_disposition=attached_pic");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("default=nw=1");
        startInfo.ArgumentList.Add(path);

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0
            || !stdout.Contains("codec_type=video", StringComparison.Ordinal)
            || !stdout.Contains("attached_pic=1", StringComparison.Ordinal))
        {
            Assert.Fail($"Expected cover-art fixture '{path}' to contain an attached_pic video stream. Exit={process.ExitCode}, stdout='{stdout}', stderr='{stderr}'.");
        }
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
