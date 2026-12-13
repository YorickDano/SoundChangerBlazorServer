using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeUrlParserTests
{
    [Theory]
    [InlineData("list=PL123", "PL123")]
    [InlineData("list=PL123&si=tracking", "PL123")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=PL456&index=2", "PL456")]
    [InlineData("https://www.youtube.com/playlist?list=PL789", "PL789")]
    [InlineData("https://www.youtube.com/playlist?LIST=PLABC", "PLABC")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=PL%20789", "PL 789")]
    public void ExtractPlaylistId_ReturnsPlaylistId(string query, string expected)
    {
        Assert.Equal(expected, YoutubeUrlParser.ExtractPlaylistId(query));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("https://www.youtube.com/watch?v=abc")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=")]
    [InlineData("https://example.com/playlist?list=PL123")]
    [InlineData("javascript:alert(1)?list=PL123")]
    public void ExtractPlaylistId_ReturnsNullWhenNoPlaylistExists(string? query)
    {
        Assert.Null(YoutubeUrlParser.ExtractPlaylistId(query));
    }
}
