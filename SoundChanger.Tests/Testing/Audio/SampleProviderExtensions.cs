using NAudio.Wave;

namespace SoundChanger.Tests.Testing.Audio;

internal static class SampleProviderExtensions
{
    public static float[] ReadAll(this ISampleProvider provider, int bufferLength = 2048)
    {
        var output = new List<float>();
        var buffer = new float[bufferLength];

        while (true)
        {
            var read = provider.Read(buffer);
            if (read == 0)
            {
                return [.. output];
            }

            for (var i = 0; i < read; i++)
            {
                output.Add(buffer[i]);
            }
        }
    }
}
