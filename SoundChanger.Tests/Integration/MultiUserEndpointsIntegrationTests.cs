using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Integration;

public class MultiUserEndpointsIntegrationTests
{
    [Fact]
    public async Task MediaEndpoint_IsolatesWorkspaces_SupportsRangeRequests_AndBlocksTraversal()
    {
        using var temp = new TempDirectory();
        await using var factory = CreateFactory(temp);

        var clientA = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        var clientB = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        var ct = TestContext.Current.CancellationToken;

        // First request mints separate sc_ws cookies for Client A and Client B.
        var homeA = await clientA.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeA.StatusCode);
        var homeB = await clientB.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeB.StatusCode);

        var storage = factory.Services.GetRequiredService<AudioStorageOptions>();
        var dpProvider = factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        var protector = dpProvider.CreateProtector(SoundChangerBlazorServer.Security.WorkspaceClaims.WorkspaceCookieProtectorPurpose);

        var setCookieA = homeA.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith("sc_ws=", StringComparison.Ordinal));
        var rawCookieA = Uri.UnescapeDataString(setCookieA.Split(';')[0]["sc_ws=".Length..]);
        var keyA = protector.Unprotect(rawCookieA);
        Assert.True(WorkspaceKey.IsGuest(keyA));

        var dirA = Path.Combine(storage.RootPath, keyA);
        Directory.CreateDirectory(dirA);
        try
        {
            var fileBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(Path.Combine(dirA, "secret.mp3"), fileBytes, ct);

            // Client A gets 200 with private, no-store & nosniff.
            var mediaA = await clientA.GetAsync("/media/secret.mp3", ct);
            Assert.Equal(HttpStatusCode.OK, mediaA.StatusCode);
            Assert.Equal("audio/mpeg", mediaA.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-store", mediaA.Headers.CacheControl?.ToString() ?? string.Empty);
            Assert.True(mediaA.Headers.CacheControl?.Private ?? false);
            Assert.Equal("nosniff", mediaA.Headers.GetValues("X-Content-Type-Options").Single());

            // Client A Range request returns 206 Partial Content.
            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/media/secret.mp3");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 15);
            var rangeResp = await clientA.SendAsync(rangeReq, ct);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            var rangeBytes = await rangeResp.Content.ReadAsByteArrayAsync(ct);
            Assert.Equal(16, rangeBytes.Length);

            // Client B (different cookie jar) gets 404 for the exact same URL.
            var mediaB = await clientB.GetAsync("/media/secret.mp3", ct);
            Assert.Equal(HttpStatusCode.NotFound, mediaB.StatusCode);

            // Path traversal attempts return 404.
            var traversal1 = await clientB.GetAsync("/media/..%2fappsettings.json", ct);
            Assert.Equal(HttpStatusCode.NotFound, traversal1.StatusCode);
            var traversal2 = await clientB.GetAsync($"/media/..%2f{keyA}%2fsecret.mp3", ct);
            Assert.Equal(HttpStatusCode.NotFound, traversal2.StatusCode);
        }
        finally
        {
            if (Directory.Exists(dirA))
            {
                Directory.Delete(dirA, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AuthEndpoints_EnforceRequireSignIn_AllowedEmails_OpenRedirect_AndLogoutAntiforgery()
    {
        using var temp = new TempDirectory();
        await using var factory = CreateFactory(
            temp,
            extraConfig: new Dictionary<string, string?>
            {
                ["Access:RequireSignIn"] = "true",
                ["Access:AllowedEmails:0"] = "owner@example.com",
                ["Google:ClientId"] = "test-client-id",
                ["Google:ClientSecret"] = "test-client-secret"
            },
            useTestHeaderAuth: true);

        var ct = TestContext.Current.CancellationToken;
        var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // RequireSignIn=true rejects anonymous GET /, /_blazor, and /media/x.mp3.
        var anonHome = await anonClient.GetAsync("/", ct);
        Assert.True(anonHome.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

        var anonMedia = await anonClient.GetAsync("/media/x.mp3", ct);
        Assert.True(anonMedia.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

        var anonBlazor = await anonClient.PostAsync("/_blazor/negotiate?negotiateVersion=1", null, ct);
        Assert.Contains(anonBlazor.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized });

        var anonBlazorGet = await anonClient.GetAsync("/_blazor", ct);
        Assert.Contains(anonBlazorGet.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized });

        // Open redirect in /auth/google/login falls back to "/".
        var loginResp = await anonClient.GetAsync("/auth/google/login?returnUrl=https://evil.example/steal", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.DoesNotContain("evil.example", loginResp.Headers.Location?.ToString() ?? string.Empty);

        // Non-allowlisted authenticated user is rejected (403 / redirect to /auth/denied).
        var deniedClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        deniedClient.DefaultRequestHeaders.Add("X-Test-UserId", "google:other");
        deniedClient.DefaultRequestHeaders.Add("X-Test-Email", "intruder@example.com");
        var deniedResp = await deniedClient.GetAsync("/", ct);
        Assert.True(
            deniedResp.StatusCode == HttpStatusCode.Forbidden
            || (deniedResp.StatusCode == HttpStatusCode.Redirect
                && (deniedResp.Headers.Location?.ToString().Contains("/auth/denied", StringComparison.Ordinal) ?? false)));

        // Allowlisted authenticated user gets 200 on /.
        var allowedClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        allowedClient.DefaultRequestHeaders.Add("X-Test-UserId", "google:owner");
        allowedClient.DefaultRequestHeaders.Add("X-Test-Email", "owner@example.com");
        var okResp = await allowedClient.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // POST /auth/logout without antiforgery token -> 400 BadRequest.
        var badLogout = await allowedClient.PostAsync("/auth/logout", new FormUrlEncodedContent([]), ct);
        Assert.Equal(HttpStatusCode.BadRequest, badLogout.StatusCode);

        // POST /auth/logout with valid antiforgery token -> 302 to "/" and deletes cookies.
        var antiforgery = factory.Services.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
        var afSetCookie = okResp.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));
        var afCookiePair = afSetCookie.Split(';')[0];
        var eqIdx = afCookiePair.IndexOf('=');
        var afCookieName = afCookiePair[..eqIdx];
        var afCookieValue = Uri.UnescapeDataString(afCookiePair[(eqIdx + 1)..]);

        var afHttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            RequestServices = factory.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "google:owner"),
                new Claim(ClaimTypes.Email, "owner@example.com")
            ], TestHeaderAuthHandler.SchemeName))
        };
        afHttpContext.Request.Headers.Cookie = $"{afCookieName}={afCookieValue}";
        var requestToken = antiforgery.GetTokens(afHttpContext).RequestToken;
        Assert.False(string.IsNullOrWhiteSpace(requestToken));

        var goodLogout = await allowedClient.PostAsync(
            "/auth/logout",
            new FormUrlEncodedContent([new KeyValuePair<string, string>("__RequestVerificationToken", requestToken!)]),
            ct);
        Assert.Equal(HttpStatusCode.Redirect, goodLogout.StatusCode);
        Assert.Equal("/", goodLogout.Headers.Location?.ToString());
        var logoutCookies = string.Join(";", goodLogout.Headers.GetValues("Set-Cookie"));
        Assert.Contains("sc_auth=", logoutCookies);
        Assert.Contains("sc_ws=", logoutCookies);
    }

    [Fact]
    public async Task RequireSignIn_WithUnconfiguredGoogle_RedirectsToAnonymousErrorPageWithoutLoop()
    {
        using var temp = new TempDirectory();
        await using var factory = CreateFactory(
            temp,
            extraConfig: new Dictionary<string, string?>
            {
                ["Access:RequireSignIn"] = "true",
                ["Google:ClientId"] = "",
                ["Google:ClientSecret"] = ""
            });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var loginResp = await client.GetAsync("/auth/google/login", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.Equal("/auth/error?reason=unconfigured", loginResp.Headers.Location?.ToString());

        var errorPage = await client.GetAsync(loginResp.Headers.Location!, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, errorPage.StatusCode);
        var body = await errorPage.Content.ReadAsStringAsync(ct);
        Assert.Contains("Google sign-in is not configured", body);
    }

    [Fact]
    public async Task YoutubeOAuthEndpoints_EnforceSingleUseCookieAndRejectReplay()
    {
        using var temp = new TempDirectory();
        var fakeTokenService = new FakeGoogleTokenService();
        await using var factory = CreateFactory(
            temp,
            extraConfig: new Dictionary<string, string?>
            {
                ["Google:ClientId"] = "test-client-id",
                ["Google:ClientSecret"] = "test-client-secret",
                ["Google:RedirectUri"] = "https://localhost:7242/oauthcallback",
                ["Google:AuthUrl"] = "https://accounts.google.com/o/oauth2/v2/auth",
                ["Google:TokenUrl"] = "https://oauth2.googleapis.com/token",
                ["Google:Scope"] = "https://www.googleapis.com/auth/youtube.readonly"
            },
            useTestHeaderAuth: true,
            configureServices: services =>
            {
                services.RemoveAll<IGoogleTokenService>();
                services.AddSingleton<IGoogleTokenService>(fakeTokenService);
            });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        client.DefaultRequestHeaders.Add("X-Test-UserId", "google:alice");
        client.DefaultRequestHeaders.Add("X-Test-Email", "alice@example.com");

        // Start YouTube connect flow: redirects to Google and sets sc_yt_oauth cookie.
        var connectResp = await client.GetAsync("/auth/youtube/connect", ct);
        Assert.Equal(HttpStatusCode.Redirect, connectResp.StatusCode);
        var googleLocation = connectResp.Headers.Location!;
        var query = QueryHelpers.ParseQuery(googleLocation.Query);
        var state = query["state"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(state));
        Assert.Equal("S256", query["code_challenge_method"]);

        // First callback succeeds and deletes sc_yt_oauth cookie.
        var callback1 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback1.StatusCode);
        Assert.Equal("/youtubemusic?auth=ok", callback1.Headers.Location?.ToString());
        Assert.Equal(1, fakeTokenService.ExchangeCalls);

        // Replay of the exact same callback URL fails because cookie was deleted.
        var callback2 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback2.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", callback2.Headers.Location?.ToString());
        Assert.Equal(1, fakeTokenService.ExchangeCalls);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        TempDirectory temp,
        IDictionary<string, string?>? extraConfig = null,
        bool useTestHeaderAuth = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var dbPath = temp.File("test-cache.db");
        var keysPath = Path.Combine(temp.Path, "dp-keys");
        Directory.CreateDirectory(keysPath);

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("HttpsRedirection:Enabled", "false");
            builder.UseSetting("YoutubeCache:DatabasePath", dbPath);
            builder.UseSetting("DataProtection:KeysPath", keysPath);

            if (extraConfig is not null)
            {
                foreach (var (k, v) in extraConfig)
                {
                    builder.UseSetting(k, v);
                }
            }

            if (useTestHeaderAuth || configureServices is not null)
            {
                builder.ConfigureServices(services =>
                {
                    if (useTestHeaderAuth)
                    {
                        services.AddAuthentication(options =>
                        {
                            options.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        })
                        .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(
                            TestHeaderAuthHandler.SchemeName,
                            _ => { });
                    }

                    configureServices?.Invoke(services);
                });
            }
        });
    }

    private sealed class TestHeaderAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestHeader";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-UserId", out var userIdValues)
                || string.IsNullOrWhiteSpace(userIdValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userIdValues.ToString())
            };

            if (Request.Headers.TryGetValue("X-Test-Email", out var emailValues)
                && !string.IsNullOrWhiteSpace(emailValues.ToString()))
            {
                claims.Add(new Claim(ClaimTypes.Email, emailValues.ToString()));
            }

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
