using SoundChanger.Core.Utils;

namespace SoundChanger.Tests.Core;

public class YoutubeIdsTests
{
    [Theory]
    [InlineData("dQw4w9WgXcQ")]
    [InlineData("H2vTrHc-OGk")]
    [InlineData("abc_123-XYZ")]
    public void IsValidVideoId_AcceptsValidIds(string videoId)
    {
        Assert.True(YoutubeIds.IsValidVideoId(videoId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("short")]
    [InlineData("waytoolongvideoid")]
    [InlineData("../etc/pass")]
    [InlineData("abc def ghi")]
    public void IsValidVideoId_RejectsInvalidIds(string? videoId)
    {
        Assert.False(YoutubeIds.IsValidVideoId(videoId));
    }

    [Theory]
    [InlineData("v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("v=dQw4w9WgXcQ&t=42", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=track123&t=12", "dQw4w9WgXcQ")]
    [InlineData("youtu.be/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ&list=RDAMVM", "dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/watch?v=H2vTrHc-OGk", "H2vTrHc-OGk")]
    [InlineData("youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("www.youtube.com/shorts/dQw4w9WgXcQ?feature=share", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ?si=xyz", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    public void TryParseVideoId_ExtractsVideoIdFromSupportedForms(string input, string expected)
    {
        Assert.True(YoutubeIds.TryParseVideoId(input, out var id));
        Assert.Equal(expected, id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("synthesizer")] // 11-char plain word must NOT be misparsed as video ID
    [InlineData("lofi hip hop beats")]
    [InlineData("https://example.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://evil-youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("javascript:alert(1)?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/short")]
    [InlineData("https://www.youtube.com/playlist?list=PL123456")]
    public void TryParseVideoId_RejectsInvalidAndNonYoutubeInputs(string? input)
    {
        Assert.False(YoutubeIds.TryParseVideoId(input, out var id));
        Assert.Equal(string.Empty, id);
    }

    [Theory]
    [InlineData("list=PL123", "PL123")]
    [InlineData("list=PL123&si=tracking", "PL123")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PL456&index=2", "PL456")]
    [InlineData("https://www.youtube.com/playlist?list=PL789", "PL789")]
    [InlineData("https://www.youtube.com/playlist?LIST=PLABC", "PLABC")]
    [InlineData("youtube.com/playlist?list=PL_SchemeLess-1", "PL_SchemeLess-1")]
    [InlineData("music.youtube.com/playlist?list=OLAK5uy_abc-123", "OLAK5uy_abc-123")]
    public void TryParsePlaylistId_ExtractsValidPlaylistIds(string input, string expected)
    {
        Assert.True(YoutubeIds.TryParsePlaylistId(input, out var id));
        Assert.Equal(expected, id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=PL%20789")] // spaces rejected by ^[A-Za-z0-9_-]{2,64}$
    [InlineData("list=a")] // too short (<2)
    [InlineData("https://example.com/playlist?list=PL123")]
    [InlineData("javascript:alert(1)?list=PL123")]
    public void TryParsePlaylistId_RejectsInvalidPlaylistIds(string? input)
    {
        Assert.False(YoutubeIds.TryParsePlaylistId(input, out var id));
        Assert.Equal(string.Empty, id);
    }

    [Fact]
    public void TryParsePlaylistId_RejectsIdsOver64Characters()
    {
        var tooLong = "list=" + new string('A', 65);
        Assert.False(YoutubeIds.TryParsePlaylistId(tooLong, out _));
    }

    [Theory]
    [InlineData("PL123456")]
    [InlineData("OLAK5uy_abc-123")]
    [InlineData("RDAMVM12345")]
    public void IsValidPlaylistId_AcceptsValidIds(string playlistId)
    {
        Assert.True(YoutubeIds.IsValidPlaylistId(playlistId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("PL 789")]
    [InlineData("PL123456\n")]
    [InlineData("PL123456\r\n")]
    public void IsValidPlaylistId_RejectsInvalidIds(string? playlistId)
    {
        Assert.False(YoutubeIds.IsValidPlaylistId(playlistId));
    }

    [Fact]
    public void VideoUrl_AndPlaylistUrl_BuildCanonicalUrlsAndValidateIds()
    {
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", YoutubeIds.VideoUrl("dQw4w9WgXcQ"));
        Assert.Equal("https://www.youtube.com/playlist?list=PL123", YoutubeIds.PlaylistUrl("PL123"));
        Assert.Throws<ArgumentException>(() => YoutubeIds.VideoUrl("bad"));
        Assert.Throws<ArgumentException>(() => YoutubeIds.PlaylistUrl("PL 789"));
        Assert.Throws<ArgumentException>(() => YoutubeIds.PlaylistUrl("PL123456\n"));
    }
}
