namespace SoundChanger.Tests.Testing.Audio;

internal static class Signals
{
    public static float[] Sine(
        int sampleRate,
        int channels,
        double seconds,
        double frequency = 440,
        float amplitude = 0.25f)
    {
        var frames = (int)(sampleRate * seconds);
        var samples = new float[frames * channels];
        for (var frame = 0; frame < frames; frame++)
        {
            var value = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * frame / sampleRate));
            for (var ch = 0; ch < channels; ch++)
            {
                samples[frame * channels + ch] = value;
            }
        }

        return samples;
    }
}
