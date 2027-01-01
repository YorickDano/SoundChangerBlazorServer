using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using FFMpegCore;
using SoundChanger.Core.Audio;

namespace SoundChanger.Tests.Testing.Audio;

/// <summary>
/// Shared FFmpeg/FFProbe media fixture helpers for tests.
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

    public static async Task<string> CreateToneMp3Async(
        string outputPath,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        var created = await FFMpegArguments
            .FromFileInput(
                $"sine=frequency=440:sample_rate=44100:duration={durationSeconds}",
                verifyExists: false,
                options => options.WithCustomArgument("-f lavfi"))
            .OutputToFile(outputPath, overwrite: true, options => options
                .WithAudioCodec("libmp3lame")
                .WithCustomArgument("-ac 2 -b:a 128k"))
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        Assert.True(created.Success);
        return outputPath;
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

    public static Task<string> CreateFlacFromWaveAsync(
        string directory,
        string fileName,
        double seconds,
        CancellationToken cancellationToken) =>
        EncodeFromWaveAsync(directory, fileName, audioCodec: "flac", forceFormat: "flac", seconds, cancellationToken);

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

    public static Task<string> CreateEncodedWavFromWaveAsync(
        string directory,
        string fileName,
        string audioCodec,
        double seconds,
        CancellationToken cancellationToken) =>
        EncodeFromWaveAsync(directory, fileName, audioCodec, forceFormat: "wav", seconds, cancellationToken);

    public static async Task<string> CreateContainerAudioAsync(
        string directory,
        string container,
        double seconds,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);

        return container switch
        {
            "wav" => AudioTestFiles.WriteWave(directory, "sample.wav", seconds: seconds),
            "mp3" => await CreateMp3FromWaveAsync(directory, "sample.mp3", seconds, cancellationToken),
            "flac" => await CreateFlacFromWaveAsync(directory, "sample.flac", seconds, cancellationToken),
            "mov" => await EncodeFromWaveAsync(directory, "sample.mov", "aac", "mov", seconds, cancellationToken),
            "m4a" => await EncodeFromWaveAsync(directory, "sample.m4a", "aac", "ipod", seconds, cancellationToken),
            "ogg" => await EncodeFromWaveAsync(directory, "sample.ogg", "libvorbis", "ogg", seconds, cancellationToken),
            "webm" => await EncodeFromWaveAsync(directory, "sample.webm", "libopus", "webm", seconds, cancellationToken),
            "mkv" => await EncodeFromWaveAsync(directory, "sample.mkv", "libopus", "matroska", seconds, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(container), $"Unsupported test container '{container}'.")
        };
    }

    private static async Task<string> EncodeFromWaveAsync(
        string directory,
        string fileName,
        string audioCodec,
        string forceFormat,
        double seconds,
        CancellationToken cancellationToken)
    {
        var wavPath = AudioTestFiles.WriteWave(directory, $"source-{Guid.NewGuid():N}.wav", seconds: seconds);
        var outputPath = Path.Combine(directory, fileName);
        var encoded = await FFMpegArguments
            .FromFileInput(wavPath)
            .OutputToFile(outputPath, overwrite: true, o => o.WithAudioCodec(audioCodec).ForceFormat(forceFormat))
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken);
        Assert.True(encoded.Success);
        return outputPath;
    }

    internal static byte[] CreateZeroPng(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // 8-bit grayscale
        WritePngChunk(ms, "IHDR"u8, ihdr);

        using (var idat = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                var scanline = new byte[width + 1];
                for (var y = 0; y < height; y++)
                {
                    zlib.Write(scanline);
                }
            }

            WritePngChunk(ms, "IDAT"u8, idat.ToArray());
        }

        WritePngChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        stream.Write(buf);
        stream.Write(type);
        stream.Write(data);

        var crc = 0xFFFF_FFFFu;
        foreach (var b in type)
        {
            crc = UpdateCrc32(crc, b);
        }

        foreach (var b in data)
        {
            crc = UpdateCrc32(crc, b);
        }

        BinaryPrimitives.WriteUInt32BigEndian(buf, crc ^ 0xFFFF_FFFFu);
        stream.Write(buf);

        static uint UpdateCrc32(uint c, byte b)
        {
            c ^= b;
            for (var i = 0; i < 8; i++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB8_8320u : c >> 1;
            }

            return c;
        }
    }

    public static Task<string> CreateMp3WithPictureAsync(
        string directory, string codec, CancellationToken ct, byte[]? image = null)
    {
        // Construct an ID3v2.3 APIC frame directly. Some FFmpeg muxers refuse GIF/WebP.
        image ??= Convert.FromBase64String(codec == "gif"
            ? "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="
            : "UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==");
        return WriteMp3WithApicFramesAsync(directory, "picture.mp3", $"image/{codec}", image, count: 1, ct);
    }

    public static Task<string> CreateMp3WithPicturesAsync(
        string directory, int count, CancellationToken ct) =>
        WriteMp3WithApicFramesAsync(directory, $"pictures-{count}.mp3", "image/png", CreateZeroPng(4, 4), count, ct);

    private static async Task<string> WriteMp3WithApicFramesAsync(
        string directory, string fileName, string mimeType, byte[] image, int count, CancellationToken ct)
    {
        var source = await CreateMp3FromWaveAsync(directory, $"source-{Guid.NewGuid():N}.mp3", 1, ct);
        var path = Path.Combine(directory, fileName);
        var file = await File.ReadAllBytesAsync(source, ct);
        var offset = file.AsSpan().StartsWith("ID3"u8)
            ? 10 + (file[6] << 21) + (file[7] << 14) + (file[8] << 7) + file[9] : 0;

        using var frames = new MemoryStream();
        Span<byte> frameHeader = stackalloc byte[10];
        for (var i = 0; i < count; i++)
        {
            var desc = count == 1 ? string.Empty : $"c{i}";
            var meta = System.Text.Encoding.ASCII.GetBytes($"\0{mimeType}\0\u0003{desc}\0");
            "APIC"u8.CopyTo(frameHeader);
            BinaryPrimitives.WriteInt32BigEndian(frameHeader.Slice(4, 4), meta.Length + image.Length);
            frameHeader[8] = 0;
            frameHeader[9] = 0;
            frames.Write(frameHeader);
            frames.Write(meta);
            frames.Write(image);
        }

        var tagBodySize = (int)frames.Length;
        Span<byte> tagHeader = stackalloc byte[10];
        "ID3\u0003"u8.CopyTo(tagHeader);
        tagHeader[4] = 0;
        tagHeader[5] = 0;
        for (var i = 0; i < 4; i++)
        {
            tagHeader[9 - i] = (byte)((tagBodySize >> (7 * i)) & 127);
        }

        await using var target = File.Create(path);
        target.Write(tagHeader);
        frames.Position = 0;
        await frames.CopyToAsync(target, ct);
        await target.WriteAsync(file.AsMemory(offset), ct);
        return path;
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

            return await CreateAudioFixtureAsync(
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

    public static async Task<string> CreateAudioFixtureAsync(
        string directory,
        string fileName,
        string audioCodec,
        string? coverPath,
        string? forceFormat,
        CancellationToken cancellationToken,
        bool includeTags = false)
    {
        Directory.CreateDirectory(directory);
        var outputPath = Path.Combine(directory, fileName);

        var input = FFMpegArguments.FromFileInput("sine=d=1", verifyExists: false, o => o.WithCustomArgument("-f lavfi"));
        if (coverPath is not null)
        {
            input = input.AddFileInput(coverPath);
        }

        var muxed = await input
            .OutputToFile(outputPath, overwrite: true, o =>
            {
                o.WithAudioCodec(audioCodec);
                if (coverPath is not null)
                {
                    o.WithCustomArgument("-map 0:a -map 1:v -c:v copy -disposition:v attached_pic");
                }
                if (string.Equals(audioCodec, "libmp3lame", StringComparison.OrdinalIgnoreCase))
                {
                    o.WithCustomArgument("-id3v2_version 3");
                }
                if (includeTags)
                {
                    o.WithCustomArgument("-metadata title=Original -metadata artist=Artist -metadata album=Album -metadata track=7 -metadata date=2025");
                }
                if (!string.IsNullOrWhiteSpace(forceFormat))
                {
                    o.ForceFormat(forceFormat);
                }
            })
            .CancellableThrough(cancellationToken)
            .ProcessAsynchronously(cancellationToken: cancellationToken);
        Assert.True(muxed.Success);

        if (coverPath is not null)
        {
            await AssertHasAttachedPictureStreamAsync(outputPath, cancellationToken);
        }
        return outputPath;
    }

    public static async Task<double> ProbeFileBitrateKbpsAsync(string path, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = GlobalFFOptions.GetFFProbeBinaryPath(GlobalFFOptions.Current),
            ArgumentList = { "-v", "error", "-show_entries", "format=bit_rate", "-of", "csv=p=0", path },
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(process);
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        Assert.Equal(0, process.ExitCode);
        return long.Parse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture) / 1000d;
    }

    public static async Task AssertHasAttachedPictureStreamAsync(string path, CancellationToken cancellationToken, bool thumbnail = false)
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
        startInfo.ArgumentList.Add("stream=codec_type,codec_name,width,height:stream_disposition=attached_pic");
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

        if (thumbnail)
        {
            Assert.Contains("codec_name=mjpeg", stdout);
            Assert.Contains("width=320", stdout);
            Assert.Contains("height=320", stdout);
        }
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
}
