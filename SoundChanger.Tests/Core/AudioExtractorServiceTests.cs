using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class AudioExtractorServiceTests
{
    [Fact]
    public async Task Extract_ReturnsOneRmsValuePerSecond()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path, seconds: 2.0);
        var file = AudioFile.Init(path, temp.Path);
        var service = new AudioExtractorService();

        var data = await service.Extract(file);

        Assert.Equal(2, data.Length);
        Assert.All(data, value => Assert.True(value > 0));
    }

    [Fact]
    public async Task Extract_ReturnsEmptyArrayForTrackShorterThanOneSecond()
    {
        using var temp = new TempDirectory();
        var path = AudioTestData.CreateWave(temp.Path, seconds: 0.1);
        var file = AudioFile.Init(path, temp.Path);

        var data = await new AudioExtractorService().Extract(file);

        Assert.Empty(data);
    }
}
