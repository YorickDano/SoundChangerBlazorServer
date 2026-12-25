using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class Mp3EncodingTests
{
    [Theory]
    [InlineData(true, "-vn -sn -dn -map 0:a:0")]
    [InlineData(false, "-vn -sn -dn")]
    public void BuildOutputArgs_WithoutCover_PreservesAudioMapping(bool mapFirstAudio, string streams)
    {
        var encoding = new Mp3Encoding(192, 2, 44100, TimeSpan.FromSeconds(2), 50000, mapFirstAudio);

        Assert.Equal($"{streams} -ac 2 -ar 44100 -b:a 192k -t 2.5 -fs 50000",
            encoding.BuildOutputArgs(includeCover: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildOutputArgs_WithCover_MapsBothInputsAndTagsFrontCover(bool mapFirstAudio)
    {
        var encoding = new Mp3Encoding(192, 2, null, TimeSpan.FromSeconds(2), 50000, mapFirstAudio);

        Assert.Equal(
            "-sn -dn -map 0:a:0 -map 1:v:0 -c:v copy -disposition:v:0 attached_pic " +
            """-metadata:s:v:0 comment="Cover (front)" -id3v2_version 3 -ac 2 -b:a 192k -t 2.5 -fs 50000""",
            encoding.BuildOutputArgs(includeCover: true));
    }
}
