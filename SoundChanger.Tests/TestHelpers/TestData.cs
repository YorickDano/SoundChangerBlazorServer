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
}
