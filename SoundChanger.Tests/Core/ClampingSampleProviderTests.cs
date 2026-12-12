using NAudio.Wave;
using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.AudioDsp)]
public class ClampingSampleProviderTests
{
    [Fact]
    public void Read_ClampsSamplesToValidRange()
    {
        var source = new ArraySampleProvider(
            [-2f, -1f, -0.25f, 0.5f, 1f, 2f],
            WaveFormat.CreateIeeeFloatWaveFormat(44100, 1));
        var provider = new ClampingSampleProvider(source);
        var buffer = new float[6];

        var read = provider.Read(buffer);

        Assert.Equal(6, read);
        Assert.Equal([-1f, -1f, -0.25f, 0.5f, 1f, 1f], buffer);
    }
}
