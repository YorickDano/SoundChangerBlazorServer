using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioFileChangeSettingsTests
{
    [Fact]
    public void Normalize_ClampsAndRoundsValues()
    {
        var settings = new AudioFileChangeSettings
        {
            Tempo = 5.123,
            Pitch = 0.001,
            Volume = -2,
            Bass = 5.5,
            Quality = 1.5,
            Mp3Bitrate = 999
        };

        settings.Normalize();

        Assert.Equal(2.0, settings.Tempo);
        Assert.Equal(0.1, settings.Pitch);
        Assert.Equal(0.0, settings.Volume);
        Assert.Equal(2.0, settings.Bass);
        Assert.Equal(1.0, settings.Quality);
        Assert.Equal(320, settings.Mp3Bitrate);
    }
}
