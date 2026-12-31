using System.Buffers.Binary;
using System.Numerics;

namespace SoundChanger.Core.Audio;

/// <summary>Identify containers from a bounded prefix, including extensionless staged uploads.</summary>
internal static class AudioContainerHeader
{
    private const int PrefixLength = 4096;

    private static ReadOnlySpan<byte> ReadPrefix(string path, Span<byte> header)
    {
        using var stream = File.OpenRead(path);
        var length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return header[..length];
    }

    public static bool UsesAudioStreamTags(string path)
    {
        var header = ReadPrefix(path, stackalloc byte[PrefixLength]);
        return header.StartsWith("OggS"u8) || IsWebm(header);
    }

    public static bool Matches(string path, MediaUploadDisposition candidate)
    {
        // Unknown or oversized headers use a playback copy.
        var header = ReadPrefix(path, stackalloc byte[PrefixLength]);
        return candidate switch
        {
            MediaUploadDisposition.KeepAsWebm => IsWebm(header),
            MediaUploadDisposition.KeepAsM4a => IsMp4Audio(header),
            _ => false
        };
    }

    internal static bool IsMp4Audio(ReadOnlySpan<byte> header)
    {
        if (header.Length < 16 || !header.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return false;
        }

        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (size < 16 || size > header.Length || size % 4 != 0)
        {
            return false;
        }

        // Require an explicit MP4 major brand. QuickTime may list compatible MP4 brands.
        var brand = header.Slice(8, 4);
        return brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("isom"u8)
            || brand.SequenceEqual("mp41"u8) || brand.SequenceEqual("mp42"u8)
            || (brand.StartsWith("iso"u8) && brand[3] is >= (byte)'2' and <= (byte)'9');
    }

    internal static bool IsWebm(ReadOnlySpan<byte> header)
    {
        if (!TryReadElement(ref header, out var id, out var fields) || id != 0x1A45DFA3)
        {
            return false;
        }

        var found = false;
        while (!fields.IsEmpty)
        {
            if (!TryReadElement(ref fields, out id, out var value))
            {
                return false;
            }

            if (id == 0x4282) // EBML DocType
            {
                if (found || !value.SequenceEqual("webm"u8))
                {
                    return false;
                }

                found = true;
            }
        }

        return found;
    }

    private static bool TryReadElement(ref ReadOnlySpan<byte> data, out uint id, out ReadOnlySpan<byte> value)
    {
        id = 0;
        value = default;
        if (data.Length < 2)
        {
            return false;
        }

        // EBML variable-length integers retain the marker bit for IDs, but strip it for sizes.
        var idBytes = BitOperations.LeadingZeroCount((uint)data[0] << 24) + 1;
        if (idBytes > 4 || data.Length <= idBytes)
        {
            return false;
        }
        foreach (var b in data[..idBytes])
        {
            id = (id << 8) | b;
        }

        data = data[idBytes..];
        var sizeBytes = BitOperations.LeadingZeroCount((uint)data[0] << 24) + 1;
        if (sizeBytes > 8 || data.Length < sizeBytes)
        {
            return false;
        }

        long length = data[0] & (0xff >> sizeBytes);
        foreach (var b in data[1..sizeBytes])
        {
            length = (length << 8) | b;
        }

        data = data[sizeBytes..];
        if (length > data.Length || length == (1L << (7 * sizeBytes)) - 1)
        {
            return false;
        }

        value = data[..(int)length];
        data = data[(int)length..];
        return true;
    }
}
