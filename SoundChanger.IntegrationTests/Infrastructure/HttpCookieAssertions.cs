namespace SoundChanger.IntegrationTests.Infrastructure;

public static class HttpCookieAssertions
{
    public const string WorkspaceCookieName = "__Host-sc_ws";

    public static string ExtractSetCookie(HttpResponseMessage response, string cookieName)
    {
        Assert.True(
            response.Headers.TryGetValues("Set-Cookie", out var cookies),
            $"Expected Set-Cookie header containing '{cookieName}'.");

        var match = cookies!.FirstOrDefault(c => c.StartsWith($"{cookieName}=", StringComparison.Ordinal));
        Assert.False(string.IsNullOrWhiteSpace(match), $"Cookie '{cookieName}' not found in Set-Cookie headers.");
        return match!;
    }

    public static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        var header = ExtractSetCookie(response, cookieName);
        var pair = header.Split(';')[0];
        return pair[(cookieName.Length + 1)..];
    }

    public static bool HasSetCookie(HttpResponseMessage response, string cookieName) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith($"{cookieName}=", StringComparison.Ordinal));

    public static void AssertHttpOnlyCookie(HttpResponseMessage response, string cookieName)
    {
        var header = ExtractSetCookie(response, cookieName);
        Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", header, StringComparison.OrdinalIgnoreCase);
    }
}
