using SoundChanger.Core.Audio;

namespace SoundChanger.Tests.Core;

public class Mp3EncodingTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void BuildOutputArgs_FileMetadataFollowsAppTags(bool cover, bool streamTags)
    {
        var input = streamTags ? Mp3Input.FileWithAudioStreamTags : Mp3Input.File;
        var encoding = new Mp3Encoding(192, 2, null, TimeSpan.FromSeconds(2), 50000, input);
        var index = cover ? 2 : 1;
        var args = encoding.BuildOutputArgs(cover, index);
        var expected = $"-map_metadata {index} -map_metadata 0" +
            (streamTags ? " -map_metadata:g 0:s:a:0" : "");

        Assert.Contains(expected + (cover ? " -c:v copy" : " -id3v2_version 3"), args);
        Assert.EndsWith("-fs 50000", args);
        var pipe = encoding with { Input = Mp3Input.PcmPipe };
        Assert.DoesNotContain("-map_metadata 0", pipe.BuildOutputArgs(cover, index));
    }

    [Theory]
    [InlineData(true, "-vn -sn -dn -map 0:a:0")]
    [InlineData(false, "-vn -sn -dn")]
    public void BuildOutputArgs_WithoutCover_PreservesAudioMapping(bool fromFile, string streams)
    {
        var encoding = new Mp3Encoding(192, 2, 44100, TimeSpan.FromSeconds(2), 50000, fromFile ? Mp3Input.File : Mp3Input.PcmPipe);

        Assert.Equal($"{streams} -ac 2 -ar 44100 -b:a 192k -t 2.5 -fs 50000",
            encoding.BuildOutputArgs(includeCover: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildOutputArgs_WithCover_MapsBothInputsAndTagsFrontCover(bool fromFile)
    {
        var encoding = new Mp3Encoding(192, 2, null, TimeSpan.FromSeconds(2), 50000, fromFile ? Mp3Input.File : Mp3Input.PcmPipe);

        Assert.Equal(
            "-sn -dn -map 0:a:0 -map 1:v:0 -c:v copy -disposition:v:0 attached_pic " +
            """-metadata:s:v:0 comment="Cover (front)" -id3v2_version 3 -ac 2 -b:a 192k -t 2.5 -fs 50000""",
            encoding.BuildOutputArgs(includeCover: true));
    }
}
