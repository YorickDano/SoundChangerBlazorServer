using System.Buffers.Binary;
using NAudio.Wave;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Writes 16-bit PCM WAV files without dithering, using symmetric 32768 scaling with rounding so
/// WAV16 -&gt; WAV16 round-trips through NAudio's <c>Pcm16BitToSampleProvider</c> are bit-exact.
/// </summary>
internal static class Pcm16WaveWriter
{
    public static void Write(string path, ISampleProvider source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(source);

        var format = source.WaveFormat;
        using var writer = new WaveFileWriter(path, new WaveFormat(format.SampleRate, 16, format.Channels));
        var floats = new float[Math.Max(format.Channels, format.SampleRate / 10 * format.Channels)]; // ~100 ms
        var bytes = new byte[floats.Length * 2];

        int read;
        while ((read = source.Read(floats)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var x = float.IsFinite(floats[i]) ? Math.Clamp(floats[i], -1f, 1f) : 0f;
                var scaled = (int)MathF.Round(x * 32768f);
                BinaryPrimitives.WriteInt16LittleEndian(
                    bytes.AsSpan(i * 2),
                    (short)Math.Clamp(scaled, short.MinValue, short.MaxValue));
            }

            writer.Write(bytes, 0, read * 2);
        }
    }
}
