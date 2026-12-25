using System.Buffers.Binary;
using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class Pcm16WaveWriterTests
{
    [Fact]
    public void Write_RoundTripsPcm16Exactly()
    {
        using var dir = new TestDirectory();
        var inputPath = dir.GetFilePath("all-shorts-in.wav");
        var outputPath = dir.GetFilePath("all-shorts-out.wav");

        const int sampleRate = 48_000;
        const int totalSamples = 65_536;
        var inputBytes = new byte[totalSamples * 2];
        for (var i = 0; i < totalSamples; i++)
        {
            var value = (short)(short.MinValue + i);
            BinaryPrimitives.WriteInt16LittleEndian(inputBytes.AsSpan(i * 2), value);
        }

        using (var writer = new WaveFileWriter(inputPath, new WaveFormat(sampleRate, 16, 1)))
        {
            writer.Write(inputBytes, 0, inputBytes.Length);
        }

        using (var reader = new WaveFileReader(inputPath))
        {
            Pcm16WaveWriter.Write(outputPath, reader.ToSampleProvider());
        }

        var outputBytes = ReadWaveDataChunk(outputPath);
        Assert.Equal(inputBytes, outputBytes);
    }

    [Fact]
    public void Write_ClampsOverRangeAndNaN()
    {
        using var dir = new TestDirectory();
        var outputPath = dir.GetFilePath("clamped.wav");
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 1);
        float[] samples = [1.5f, -1.5f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1.0f, -1.0f, 0f];

        Pcm16WaveWriter.Write(outputPath, new ArraySampleProvider(samples, format));

        var raw = ReadWaveDataChunk(outputPath);
        Assert.Equal(samples.Length * 2, raw.Length);

        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(0, 2)));
        Assert.Equal(short.MinValue, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(2, 2)));
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(4, 2)));
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(6, 2)));
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(8, 2)));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(10, 2)));
        Assert.Equal(short.MinValue, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(12, 2)));
        Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(14, 2)));
    }

    private static byte[] ReadWaveDataChunk(string path)
    {
        using var reader = new WaveFileReader(path);
        var data = new byte[reader.Length];
        var read = reader.Read(data, 0, data.Length);
        Assert.Equal(data.Length, read);
        return data;
    }
}
