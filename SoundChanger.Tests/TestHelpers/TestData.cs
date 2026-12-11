using Microsoft.Data.Sqlite;
using NAudio.Wave;

namespace SoundChanger.Tests.TestHelpers;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "soundchanger-tests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            // Pooled SQLite connections keep the database file open on Windows.
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Test cleanup is best effort.
        }
    }
}

internal static class AudioTestData
{
    public static string CreateWave(string directory, string name = "tone.wav", double seconds = 1.0)
    {
        const int sampleRate = 44100;
        var path = System.IO.Path.Combine(directory, name);
        var sampleCount = (int)(sampleRate * seconds);
        var samples = new float[sampleCount];

        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 440 * i / sampleRate));
        }

        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    public static string CreateAiff(string directory, string name = "tone.aiff", double seconds = 1.0)
    {
        const int sampleRate = 44100;
        var sampleCount = (int)(sampleRate * seconds);
        var soundDataBytes = sampleCount * 2; // 16-bit mono PCM
        var ssndChunkSize = 8 + soundDataBytes;
        var formSize = 4 + (8 + 18) + (8 + ssndChunkSize);

        var path = System.IO.Path.Combine(directory, name);
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);

        WriteAscii(writer, "FORM");
        WriteBigEndianInt32(writer, formSize);
        WriteAscii(writer, "AIFF");

        // COMM chunk: 1 channel, sampleCount frames, 16-bit, 44100 Hz (80-bit IEEE 754 extended).
        WriteAscii(writer, "COMM");
        WriteBigEndianInt32(writer, 18);
        WriteBigEndianInt16(writer, 1);
        WriteBigEndianInt32(writer, sampleCount);
        WriteBigEndianInt16(writer, 16);
        writer.Write([0x40, 0x0E, 0xAC, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]); // 44100.0

        // SSND chunk: offset=0, blockSize=0, followed by silent 16-bit PCM frames.
        WriteAscii(writer, "SSND");
        WriteBigEndianInt32(writer, ssndChunkSize);
        WriteBigEndianInt32(writer, 0);
        WriteBigEndianInt32(writer, 0);
        writer.Write(new byte[soundDataBytes]);

        return path;
    }

    private static void WriteAscii(BinaryWriter writer, string text) =>
        writer.Write(System.Text.Encoding.ASCII.GetBytes(text));

    private static void WriteBigEndianInt16(BinaryWriter writer, short value)
    {
        Span<byte> buf = stackalloc byte[2];
        System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(buf, value);
        writer.Write(buf);
    }

    private static void WriteBigEndianInt32(BinaryWriter writer, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf, value);
        writer.Write(buf);
    }
}
