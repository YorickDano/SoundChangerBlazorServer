using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using NAudio.Wave;

namespace SoundChanger.Tests.Testing.Audio;

/// <summary>
/// Generates and caches synthetic WAV/AIFF/MP3-stub audio buffers in memory so repeated
/// test runs write precomputed bytes directly instead of recomputing sine waves.
/// </summary>
internal static class AudioTestFiles
{
    private const int DefaultSampleRate = 44100;

    private static readonly ConcurrentDictionary<(double Seconds, int SampleRate), byte[]> WaveCache = new();
    private static readonly ConcurrentDictionary<(double Seconds, int SampleRate), byte[]> AiffCache = new();

    public static byte[] GetWaveBytes(double seconds = 1.0, int sampleRate = DefaultSampleRate) =>
        WaveCache.GetOrAdd((seconds, sampleRate), static key => BuildWaveBytes(key.Seconds, key.SampleRate));

    public static byte[] GetAiffBytes(double seconds = 1.0, int sampleRate = DefaultSampleRate) =>
        AiffCache.GetOrAdd((seconds, sampleRate), static key => BuildAiffBytes(key.Seconds, key.SampleRate));

    public static byte[] GetMp3StubBytes(int? sizeBytes = null)
    {
        var length = Math.Max(4, sizeBytes ?? 4);
        var bytes = new byte[length];
        bytes[0] = 0x49; // 'I'
        bytes[1] = 0x44; // 'D'
        bytes[2] = 0x33; // '3'
        return bytes;
    }

    public static string WriteWave(
        string directory,
        string name = "tone.wav",
        double seconds = 1.0,
        int sampleRate = DefaultSampleRate)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, GetWaveBytes(seconds, sampleRate));
        return path;
    }

    public static string WritePcmWave(
        string directory,
        string name,
        double seconds,
        int sampleRate,
        int channels,
        int bitsPerSample = 16,
        bool extensible = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        WaveFormat format = extensible
            ? new WaveFormatExtensible(sampleRate, bitsPerSample, channels)
            : new WaveFormat(sampleRate, bitsPerSample, channels);

        var frameCount = (int)(sampleRate * seconds);
        var samples = new float[frameCount * channels];
        for (var frame = 0; frame < frameCount; frame++)
        {
            var value = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * frame / sampleRate));
            for (var ch = 0; ch < channels; ch++)
            {
                samples[frame * channels + ch] = value;
            }
        }

        using var writer = new WaveFileWriter(path, format);
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    public static string WriteAiff(
        string directory,
        string name = "tone.aiff",
        double seconds = 1.0,
        int sampleRate = DefaultSampleRate)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, GetAiffBytes(seconds, sampleRate));
        return path;
    }

    public static string WriteMp3Stub(string directory, string name = "ready.mp3", int? sizeBytes = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, GetMp3StubBytes(sizeBytes));
        return path;
    }

    private static byte[] BuildWaveBytes(double seconds, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        var sampleCount = (int)(sampleRate * seconds);
        var samples = new float[sampleCount];

        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 440 * i / sampleRate));
        }

        using var memory = new MemoryStream();
        using (var writer = new WaveFileWriter(memory, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            writer.WriteSamples(samples, 0, samples.Length);
        }

        return memory.ToArray();
    }

    private static byte[] BuildAiffBytes(double seconds, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        var sampleCount = (int)(sampleRate * seconds);
        var soundDataBytes = sampleCount * 2; // 16-bit mono PCM
        var ssndChunkSize = 8 + soundDataBytes;
        var formSize = 4 + (8 + 18) + (8 + ssndChunkSize);

        using var stream = new MemoryStream(formSize + 8);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        WriteAscii(writer, "FORM");
        WriteBigEndianInt32(writer, formSize);
        WriteAscii(writer, "AIFF");

        // COMM chunk: 1 channel, sampleCount frames, 16-bit, sampleRate (80-bit IEEE 754 extended).
        WriteAscii(writer, "COMM");
        WriteBigEndianInt32(writer, 18);
        WriteBigEndianInt16(writer, 1);
        WriteBigEndianInt32(writer, sampleCount);
        WriteBigEndianInt16(writer, 16);
        WriteExtended80(writer, sampleRate);

        // SSND chunk: offset=0, blockSize=0, followed by silent 16-bit PCM frames.
        WriteAscii(writer, "SSND");
        WriteBigEndianInt32(writer, ssndChunkSize);
        WriteBigEndianInt32(writer, 0);
        WriteBigEndianInt32(writer, 0);
        writer.Write(new byte[soundDataBytes]);

        return stream.ToArray();
    }

    private static void WriteAscii(BinaryWriter writer, string text) =>
        writer.Write(Encoding.ASCII.GetBytes(text));

    private static void WriteBigEndianInt16(BinaryWriter writer, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(buf, value);
        writer.Write(buf);
    }

    private static void WriteBigEndianInt32(BinaryWriter writer, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        writer.Write(buf);
    }

    /// <summary>
    /// Encodes a positive integer sample rate as a big-endian 80-bit IEEE 754 extended float
    /// for AIFF COMM headers (e.g. 44100 -> 40 0E AC 44 00 00 00 00 00 00).
    /// </summary>
    private static void WriteExtended80(BinaryWriter writer, int value)
    {
        var bits = (ulong)value;
        var highestBit = 63 - System.Numerics.BitOperations.LeadingZeroCount(bits);
        var exponent = (ushort)(16383 + highestBit);
        var mantissa = bits << (63 - highestBit);

        Span<byte> buf = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(buf[..2], exponent);
        BinaryPrimitives.WriteUInt64BigEndian(buf[2..], mantissa);
        writer.Write(buf);
    }
}
