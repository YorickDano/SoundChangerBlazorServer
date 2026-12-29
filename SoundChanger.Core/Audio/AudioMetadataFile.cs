using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Writes sanitized <c>FFMETADATA1</c> tag files (and RFC 7845 <c>METADATA_BLOCK_PICTURE</c>
/// for Opus cover art) to a short-lived temp file so untrusted track titles and artists never
/// touch FFmpeg command-line arguments.
/// </summary>
internal sealed class AudioMetadataFile : IDisposable
{
    public const string InputArgs = "-protocol_whitelist file -f ffmetadata";

    private const int MaxTagLength = 256;
    private static readonly byte[] JpegMimeBytes = "image/jpeg"u8.ToArray();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private AudioMetadataFile(string path) => Path = path;

    public string Path { get; }

    public static AudioMetadataFile? TryCreate(
        AudioMetadata? metadata,
        CoverArt? opusCover = null,
        ILogger? logger = null)
    {
        var content = BuildContent(metadata, opusCover);
        if (content is null)
        {
            return null;
        }

        string? path = null;
        try
        {
            var candidate = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sc-meta-{Guid.NewGuid():N}.txt");
            using var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            path = candidate;
            var bytes = Utf8NoBom.GetBytes(content);
            stream.Write(bytes);
            return new AudioMetadataFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (path is not null)
            {
                StorageFileHelper.TryDeleteFile(path);
            }

            logger?.LogWarning("Skipped audio metadata ({ExceptionType}).", ex.GetType().Name);
            return null;
        }
    }

    internal static string? BuildContent(AudioMetadata? metadata, CoverArt? opusCover = null)
    {
        var title = NormalizeTagValue(metadata?.Title);
        var artist = NormalizeTagValue(metadata?.Artist);

        if (title is null && artist is null && opusCover is null)
        {
            return null;
        }

        var sb = new StringBuilder(";FFMETADATA1\n");
        if (title is not null)
        {
            sb.Append("title=");
            AppendEscapedValue(sb, title);
            sb.Append('\n');
        }

        if (artist is not null)
        {
            sb.Append("artist=");
            AppendEscapedValue(sb, artist);
            sb.Append('\n');
        }

        if (opusCover is not null)
        {
            sb.Append("METADATA_BLOCK_PICTURE=");
            AppendEscapedValue(sb, EncodeFlacPictureBlockBase64(opusCover.Jpeg.Span));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    internal static string EncodeFlacPictureBlockBase64(ReadOnlySpan<byte> jpeg)
    {
        // RFC 7845 / FLAC METADATA_BLOCK_PICTURE:
        // 8 big-endian uint32 header fields (32 bytes) + MIME bytes + JPEG payload.
        var block = new byte[32 + JpegMimeBytes.Length + jpeg.Length];
        var offset = 0;

        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(offset, 4), 3); // Cover (front)
        offset += 4;
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(offset, 4), (uint)JpegMimeBytes.Length);
        offset += 4;
        JpegMimeBytes.CopyTo(block.AsSpan(offset));
        offset += JpegMimeBytes.Length;

        // Description length (0), width (0), height (0), depth (0), indexed colors (0) stay zeroed.
        offset += 20;

        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(offset, 4), (uint)jpeg.Length);
        offset += 4;
        jpeg.CopyTo(block.AsSpan(offset));

        return Convert.ToBase64String(block);
    }

    private static string? NormalizeTagValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, MaxTagLength));
        var previousWasSpace = false;

        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch))
            {
                if (!previousWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }

                continue;
            }

            sb.Append(ch);
            previousWasSpace = false;
            if (sb.Length >= MaxTagLength)
            {
                break;
            }
        }

        var cleaned = sb.ToString().Trim();
        if (cleaned.Length > 0 && char.IsHighSurrogate(cleaned[^1]))
        {
            cleaned = cleaned[..^1].TrimEnd();
        }

        // FFmpeg's ffmetadec.c treats any trailing '\' before '\n' as a line continuation even when escaped as '\\'.
        cleaned = cleaned.TrimEnd('\\').TrimEnd();

        return cleaned.Length > 0 ? cleaned : null;
    }

    private static void AppendEscapedValue(StringBuilder sb, string value)
    {
        foreach (var ch in value)
        {
            if (ch is '\\' or '=' or ';' or '#')
            {
                sb.Append('\\');
            }

            sb.Append(ch);
        }
    }

    public void Dispose() => StorageFileHelper.TryDeleteFile(Path);
}
