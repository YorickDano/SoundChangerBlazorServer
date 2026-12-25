namespace SoundChanger.Tests.Testing.Audio;

internal static class AudioAssertions
{
    /// <summary>
    /// Verifies that no run of <paramref name="maxAllowedConsecutive"/> or more consecutive
    /// samples stays pegged at the same magnitude at or above <paramref name="threshold"/>.
    /// </summary>
    public static void AssertNoFlatTopRuns(
        ReadOnlySpan<float> samples,
        float threshold = 0.999f,
        int maxAllowedConsecutive = 3)
    {
        var runLength = 1;
        for (var i = 1; i < samples.Length; i++)
        {
            var current = MathF.Abs(samples[i]);
            var previous = MathF.Abs(samples[i - 1]);
            if (current >= threshold && MathF.Abs(current - previous) < 1e-5f)
            {
                runLength++;
                Assert.True(
                    runLength < maxAllowedConsecutive,
                    $"Detected flat-top run of {runLength} consecutive samples at index {i} (value {samples[i]:F6}).");
            }
            else
            {
                runLength = 1;
            }
        }
    }
}
