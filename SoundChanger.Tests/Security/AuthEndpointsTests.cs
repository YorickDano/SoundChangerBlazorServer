using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Endpoints;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class AuthEndpointsTests
{
    [Theory]
    [InlineData("/", "/")]
    [InlineData("/cutter", "/cutter")]
    [InlineData("/youtubemusic?auth=ok", "/youtubemusic?auth=ok")]
    public void NormalizeLocalReturnUrl_PreservesSafeLocalPaths(string input, string expected)
    {
        Assert.Equal(expected, AuthEndpoints.NormalizeLocalReturnUrl(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("/\t/evil.example")]
    [InlineData("/\r\nSet-Cookie: a=b")]
    [InlineData("~/cutter")]
    [InlineData(" /cutter")]
    public void NormalizeLocalReturnUrl_RejectsExternalAndControlCharUrls(string? input)
    {
        Assert.Equal("/", AuthEndpoints.NormalizeLocalReturnUrl(input));
    }
}
