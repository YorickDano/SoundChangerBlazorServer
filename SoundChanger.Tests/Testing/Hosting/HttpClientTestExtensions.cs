using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SoundChanger.Core.Options;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Hosting;

internal static class HttpClientTestExtensions
{
    public static HttpClient WithTestUser(this HttpClient client, string userId, string email)
    {
        client.DefaultRequestHeaders.Remove(TestHeaderAuthHandler.UserIdHeader);
        client.DefaultRequestHeaders.Remove(TestHeaderAuthHandler.EmailHeader);
        client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.UserIdHeader, userId);
        client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.EmailHeader, email);
        return client;
    }

    public static string ReadGuestWorkspaceKey(
        this SoundChangerWebAppFactory factory,
        HttpResponseMessage response)
    {
        var dpProvider = factory.Services.GetRequiredService<IDataProtectionProvider>();
        var protector = dpProvider.CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose);
        var (_, rawCookie) = ParseSetCookie(response, $"{AuthConstants.GuestWorkspaceCookieName}=");
        return protector.Unprotect(rawCookie);
    }

    public static async Task<string> SeedWorkspaceFileAsync(
        this SoundChangerWebAppFactory factory,
        string workspaceKey,
        string fileName,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        var storage = factory.Services.GetRequiredService<AudioStorageOptions>();
        var dir = Path.Combine(storage.RootPath, workspaceKey);
        Directory.CreateDirectory(dir);
        var fullPath = Path.Combine(dir, fileName);
        await File.WriteAllBytesAsync(fullPath, content, cancellationToken);
        return fullPath;
    }

    public static Task<HttpResponseMessage> PostWithAntiforgeryAsync(
        this HttpClient client,
        SoundChangerWebAppFactory factory,
        string requestUri,
        HttpResponseMessage tokenSourceResponse,
        string userId,
        string email,
        IEnumerable<KeyValuePair<string, string>>? extraFields = null,
        CancellationToken cancellationToken = default)
    {
        var antiforgery = factory.Services.GetRequiredService<IAntiforgery>();
        var (afCookieName, afCookieValue) = ParseSetCookie(tokenSourceResponse, ".AspNetCore.Antiforgery.");

        var afHttpContext = new DefaultHttpContext
        {
            RequestServices = factory.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Email, email)
            ], TestHeaderAuthHandler.SchemeName))
        };
        afHttpContext.Request.Headers.Cookie = $"{afCookieName}={afCookieValue}";

        var requestToken = antiforgery.GetTokens(afHttpContext).RequestToken
            ?? throw new InvalidOperationException("Failed to generate antiforgery request token.");

        var fields = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", requestToken)
        };
        if (extraFields is not null)
        {
            fields.AddRange(extraFields);
        }

        return client.PostAsync(requestUri, new FormUrlEncodedContent(fields), cancellationToken);
    }

    private static (string Name, string Value) ParseSetCookie(HttpResponseMessage response, string namePrefix)
    {
        var setCookie = response.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith(namePrefix, StringComparison.Ordinal));
        var pair = setCookie.Split(';')[0];
        var eqIdx = pair.IndexOf('=');
        return (pair[..eqIdx], Uri.UnescapeDataString(pair[(eqIdx + 1)..]));
    }
}
