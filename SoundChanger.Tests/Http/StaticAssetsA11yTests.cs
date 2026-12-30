using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using SoundChanger.Tests.Testing.Hosting;

namespace SoundChanger.Tests.Http;

public partial class StaticAssetsA11yTests(DefaultWebAppFixture fixture)
    : IClassFixture<DefaultWebAppFixture>
{
    [GeneratedRegex(@":root\s*\{([^}]*)\}", RegexOptions.Singleline)]
    private static partial Regex RootBlockRegex();

    [Theory]
    [InlineData("--text")]
    [InlineData("--text-muted")]
    [InlineData("--text-faint")]
    public async Task TextToken_MeetsWcagAaContrast(string token)
    {
        using var client = fixture.Factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync("/css/main.css", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var css = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var rootMatch = RootBlockRegex().Match(css);
        Assert.True(rootMatch.Success, "Could not locate :root block in /css/main.css.");
        var rootBlock = rootMatch.Groups[1].Value;

        var fg = ExtractHexToken(rootBlock, token);
        var bg = ExtractHexToken(rootBlock, "--bg");
        var surface3 = ExtractHexToken(rootBlock, "--surface-3");

        var onBg = ContrastRatio(fg, bg);
        var onSurface = ContrastRatio(fg, surface3);

        Assert.True(onBg >= 4.5, $"{token} ({fg}) vs --bg ({bg}) contrast {onBg:F2}:1 is below WCAG AA 4.5:1.");
        Assert.True(onSurface >= 4.5, $"{token} ({fg}) vs --surface-3 ({surface3}) contrast {onSurface:F2}:1 is below WCAG AA 4.5:1.");
    }

    private static string ExtractHexToken(string rootBlock, string tokenName)
    {
        var match = Regex.Match(
            rootBlock,
            $@"{Regex.Escape(tokenName)}\s*:\s*(#[0-9a-fA-F]{{6}})\b");
        Assert.True(match.Success, $"Token {tokenName} was not found as a 6-digit hex color in :root.");
        return match.Groups[1].Value;
    }

    private static double ContrastRatio(string hexA, string hexB)
    {
        var lumA = RelativeLuminance(hexA);
        var lumB = RelativeLuminance(hexB);
        var lighter = Math.Max(lumA, lumB);
        var darker = Math.Min(lumA, lumB);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        var r = Linearize(int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        var g = Linearize(int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        var b = Linearize(int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Linearize(int channel)
    {
        var s = channel / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
