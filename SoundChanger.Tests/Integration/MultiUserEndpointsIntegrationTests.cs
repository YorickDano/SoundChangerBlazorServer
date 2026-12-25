using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Hosting;
using SoundChangerBlazorServer.DependencyInjection;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Integration)]
public class MultiUserEndpointsIntegrationTests(DefaultWebAppFixture defaultFixture)
    : IClassFixture<DefaultWebAppFixture>
{
    [Fact]
    public async Task HealthEndpoint_ReturnsOkAnonymouslyWithoutMintingGuestCookie()
    {
        var client = defaultFixture.Factory.CreateNoRedirectClient();
        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("ok", body, StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task MediaEndpoint_IsolatesWorkspaces_SupportsRangeRequests_AndBlocksTraversal()
    {
        var factory = defaultFixture.Factory;
        var clientA = factory.CreateNoRedirectClient();
        var clientB = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        var homeA = await clientA.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeA.StatusCode);
        var homeB = await clientB.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeB.StatusCode);

        var keyA = factory.ReadGuestWorkspaceKey(homeA);
        Assert.True(WorkspaceKey.IsGuest(keyA));

        var fileBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        await factory.SeedWorkspaceFileAsync(keyA, "secret.mp3", fileBytes, ct);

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

        // Client B gets 404 for the exact same URL.
        var mediaB = await clientB.GetAsync("/media/secret.mp3", ct);
        Assert.Equal(HttpStatusCode.NotFound, mediaB.StatusCode);

        // Path traversal attempts return 404.
        var traversal1 = await clientB.GetAsync("/media/..%2fappsettings.json", ct);
        Assert.Equal(HttpStatusCode.NotFound, traversal1.StatusCode);
        var traversal2 = await clientB.GetAsync($"/media/..%2f{keyA}%2fsecret.mp3", ct);
        Assert.Equal(HttpStatusCode.NotFound, traversal2.StatusCode);
    }

    [Fact]
    public async Task CoverEndpoint_CachesOnlyOwnerHitsAndHonorsETag()
    {
        var factory = defaultFixture.Factory;
        var owner = factory.CreateNoRedirectClient();
        var other = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;
        var key = factory.ReadGuestWorkspaceKey(await owner.GetAsync("/", ct));
        await other.GetAsync("/", ct);
        var workspace = factory.Services.GetRequiredService<IUserWorkspaceManager>().GetOrCreate(key);
        var cover = new CoverArt([255, 216, 255, 217]);
        var file = workspace.AudioService.AddTrack(new AudioFile { FileNameWithoutExtension = "art", Cover = cover });
        var response = await owner.GetAsync(file.ArtworkUrl, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(cover.Jpeg.ToArray(), await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(TimeSpan.FromDays(1), response.Headers.CacheControl?.MaxAge);
        Assert.Contains("immutable", response.Headers.CacheControl!.ToString());
        owner.DefaultRequestHeaders.IfNoneMatch.Add(response.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await owner.GetAsync(file.ArtworkUrl, ct)).StatusCode);
        foreach (var missing in new[] { await other.GetAsync(file.ArtworkUrl, ct), await owner.GetAsync("/media/covers/bad", ct) })
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.True(missing.Headers.CacheControl?.NoStore);
        }
    }

    [Fact]
    public async Task MediaPeaksEndpoint_ReturnsQuantizedPeaks_IsolatesWorkspaces_AndRejectsInvalidRequests()
    {
        var factory = defaultFixture.Factory;
        var clientA = factory.CreateNoRedirectClient();
        var clientB = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;

        var homeA = await clientA.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeA.StatusCode);
        var homeB = await clientB.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, homeB.StatusCode);

        var keyA = factory.ReadGuestWorkspaceKey(homeA);
        var wavBytes = AudioTestFiles.GetWaveBytes(seconds: 0.5);
        await factory.SeedWorkspaceFileAsync(keyA, "sample.wav", wavBytes, ct);
        await factory.SeedWorkspaceFileAsync(keyA, "corrupt.wav", [0xDE, 0xAD, 0xBE, 0xEF], ct);
        await factory.SeedWorkspaceFileAsync(keyA, "notes.txt", "hello"u8.ToArray(), ct);

        // Guest A receives 200 OK with 3200 quantized bytes and strict cache/security headers.
        var peaksA = await clientA.GetAsync("/media/sample.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.OK, peaksA.StatusCode);
        Assert.Equal("application/octet-stream", peaksA.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", peaksA.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.True(peaksA.Headers.CacheControl?.Private ?? false);
        Assert.Equal("nosniff", peaksA.Headers.GetValues("X-Content-Type-Options").Single());
        var payload = await peaksA.Content.ReadAsByteArrayAsync(ct);
        Assert.Equal(SoundChanger.Core.Audio.WaveformPeaksExtractor.DefaultBucketCount, payload.Length);
        Assert.Contains(payload, b => b > 0);

        // Guest B gets 404 for the exact same file.
        var peaksB = await clientB.GetAsync("/media/sample.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.NotFound, peaksB.StatusCode);

        // Path traversal and disallowed extensions return 404.
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync("/media/..%2fappsettings.json/peaks", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync("/media/notes.txt/peaks", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync("/media/data.json/peaks", ct)).StatusCode);
        var missingResp = await clientA.GetAsync("/media/missing.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
        Assert.Contains("no-store", missingResp.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.True(missingResp.Headers.CacheControl?.Private ?? false);
        Assert.Equal("nosniff", missingResp.Headers.GetValues("X-Content-Type-Options").Single());

        // Corrupt existing audio fails closed with 422 and retains strict cache/security headers.
        var corruptResp = await clientA.GetAsync("/media/corrupt.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, corruptResp.StatusCode);
        Assert.Contains("no-store", corruptResp.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.True(corruptResp.Headers.CacheControl?.Private ?? false);
        Assert.Equal("nosniff", corruptResp.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task YoutubeOAuthEndpoints_EnforceSingleUseCookieAndRejectReplay()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        var userId = $"google:alice-{Guid.NewGuid():N}";
        var client = factory.CreateNoRedirectClient().WithTestUser(userId, "alice@example.com");

        var callsBefore = factory.GoogleOAuthClient.ExchangeCalls;

        // Start YouTube connect flow: redirects to Google and sets sc_yt_oauth cookie.
        var connectResp = await client.GetAsync("/auth/youtube/connect", ct);
        Assert.Equal(HttpStatusCode.Redirect, connectResp.StatusCode);
        var query = QueryHelpers.ParseQuery(connectResp.Headers.Location!.Query);
        var state = query["state"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(state));
        Assert.Equal("S256", query["code_challenge_method"]);

        // First callback succeeds and deletes sc_yt_oauth cookie.
        var callback1 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback1.StatusCode);
        Assert.Equal("/youtubemusic?auth=ok", callback1.Headers.Location?.ToString());
        Assert.Equal(callsBefore + 1, factory.GoogleOAuthClient.ExchangeCalls);

        // Replay of the exact same callback URL fails because cookie was deleted.
        var callback2 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback2.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", callback2.Headers.Location?.ToString());
        Assert.Equal(callsBefore + 1, factory.GoogleOAuthClient.ExchangeCalls);
    }

    [Fact]
    public async Task RequireSignIn_WithUnconfiguredGoogle_RedirectsToAnonymousErrorPageWithoutLoop()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.UseTestHeaderAuth = false;
            options.Configuration["Access:RequireSignIn"] = "true";
            options.Configuration["Google:ClientId"] = string.Empty;
            options.Configuration["Google:ClientSecret"] = string.Empty;
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient(handleCookies: false);

        var loginResp = await client.GetAsync("/auth/google/login", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.Equal("/auth/error?reason=unconfigured", loginResp.Headers.Location?.ToString());

        var errorPage = await client.GetAsync(loginResp.Headers.Location!, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, errorPage.StatusCode);
        var body = await errorPage.Content.ReadAsStringAsync(ct);
        Assert.Contains("Google sign-in is not configured", body);
    }

    [Fact]
    public async Task AllowedNetworks_BlocksUnmatchedClientsAndAllowsForwardedProxyClientInAllowlist()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.UseTestHeaderAuth = false;
            options.Configuration["Access:AllowedNetworks:0"] = "198.51.100.0/24";
            options.Configuration["ReverseProxy:Enabled"] = "true";
            options.Configuration["ReverseProxy:KnownNetworks:0"] = "0.0.0.0/0";
            options.Configuration["ReverseProxy:KnownNetworks:1"] = "::/0";
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient(handleCookies: false);

        using var denied = await client.GetAsync("/health", ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var forwardedAllowed = new HttpRequestMessage(HttpMethod.Get, "/health");
        forwardedAllowed.Headers.Add("X-Forwarded-For", "198.51.100.42");
        using var allowedResp = await client.SendAsync(forwardedAllowed, ct);
        Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);

        using var forwardedDenied = new HttpRequestMessage(HttpMethod.Get, "/health");
        forwardedDenied.Headers.Add("X-Forwarded-For", "203.0.113.99");
        using var deniedForwardedResp = await client.SendAsync(forwardedDenied, ct);
        Assert.Equal(HttpStatusCode.Forbidden, deniedForwardedResp.StatusCode);
    }

    [Fact]
    public async Task UploadEndpoint_EnforcesAntiforgery_SizeLimit_AndSavesValidAudio()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient();

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);

        var wavBytes = AudioTestFiles.GetWaveBytes(seconds: 0.5);

        // Missing antiforgery token -> 400.
        using (var noAfContent = new ByteArrayContent(wavBytes))
        {
            noAfContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var noAfReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = noAfContent };
            noAfReq.Headers.Add("X-File-Name", "track.wav");
            using var noAfResp = await client.SendAsync(noAfReq, ct);
            Assert.Equal(HttpStatusCode.BadRequest, noAfResp.StatusCode);
        }

        // Valid upload with antiforgery -> 200 with trackId.
        var afToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(factory, home);
        using (var validContent = new ByteArrayContent(wavBytes))
        {
            validContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var validReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = validContent };
            validReq.Headers.Add("RequestVerificationToken", afToken);
            validReq.Headers.Add("X-File-Name", "my%20track.wav");
            using var validResp = await client.SendAsync(validReq, ct);
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
            var body = await validResp.Content.ReadAsStringAsync(ct);
            Assert.Contains("trackId", body, StringComparison.Ordinal);
        }

        // Oversized upload -> 413 Payload Too Large.
        await using var tightFactory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["AudioLimits:MaxUploadMegabytes"] = "0.001";
        });
        var tightClient = tightFactory.CreateNoRedirectClient();
        using var tightHome = await tightClient.GetAsync("/", ct);
        var tightAfToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(tightFactory, tightHome);
        using (var oversizedContent = new ByteArrayContent(wavBytes))
        {
            oversizedContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var oversizedReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = oversizedContent };
            oversizedReq.Headers.Add("RequestVerificationToken", tightAfToken);
            oversizedReq.Headers.Add("X-File-Name", "big.wav");
            using var oversizedResp = await tightClient.SendAsync(oversizedReq, ct);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedResp.StatusCode);
        }
    }

    [Fact]
    public async Task ProductionMode_UsesHostPrefixAndSecureFlagOnGuestCookie()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production;
            options.UseTestHeaderAuth = false;
        });

        using var client = factory.CreateNoRedirectClient(handleCookies: false);
        using var home = await client.GetAsync("/", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var setCookies = home.Headers.GetValues("Set-Cookie").ToArray();
        var guestCookie = Assert.Single(setCookies, c => c.StartsWith($"{AuthConstants.HostPrefix}{AuthConstants.GuestWorkspaceCookieName}=", StringComparison.Ordinal));
        Assert.Contains("Secure", guestCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HttpOnly", guestCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(setCookies, c => c.StartsWith($"{AuthConstants.AntiforgeryCookieName}=", StringComparison.Ordinal));
        Assert.DoesNotContain(setCookies, c => c.StartsWith($"{AuthConstants.HostPrefix}{AuthConstants.AntiforgeryCookieName}=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WebSocketOriginGuard_BlocksCrossOrigin_AndAllowsNormalizedConfiguredAndSameOrigin()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["WebSockets:AllowedOrigins:0"] = "https://extra.example:443";
        });

        var ct = TestContext.Current.CancellationToken;
        var wsUri = new Uri("ws://localhost/_blazor");

        // Cross-origin upgrade must be rejected with 403 by the pipeline guard.
        var blockedClient = factory.Server.CreateWebSocketClient();
        blockedClient.ConfigureRequest = req => req.Headers.Origin = "https://evil.example";
        var blockedEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => blockedClient.ConnectAsync(wsUri, ct));
        Assert.Contains("403", blockedEx.Message, StringComparison.Ordinal);

        // Configured origin with default port normalized (:443 stripped) must pass the origin guard.
        var allowedConfiguredClient = factory.Server.CreateWebSocketClient();
        allowedConfiguredClient.ConfigureRequest = req => req.Headers.Origin = "https://extra.example";
        using var configuredSocket = await allowedConfiguredClient.ConnectAsync(wsUri, ct);
        Assert.NotNull(configuredSocket);

        // Same-origin upgrade must also pass even when WebSockets:AllowedOrigins is non-empty.
        var sameOriginClient = factory.Server.CreateWebSocketClient();
        sameOriginClient.ConfigureRequest = req => req.Headers.Origin = "http://localhost";
        using var sameOriginSocket = await sameOriginClient.ConnectAsync(wsUri, ct);
        Assert.NotNull(sameOriginSocket);
    }

    [Theory]
    [InlineData("http", "localhost", 5000, "http://localhost:5000", true)]
    [InlineData("https", "example.com", null, "https://example.com", true)]
    [InlineData("https", "example.com", 443, "https://example.com", true)]
    [InlineData("https", "example.com", null, "https://evil.example", false)]
    [InlineData("https", "example.com", null, "http://example.com", false)]
    [InlineData("https", "example.com", null, "", false)]
    [InlineData("https", "example.com", null, "not-a-uri", false)]
    public void IsAllowedWebSocketOrigin_EnforcesSameOrigin(
        string scheme,
        string host,
        int? port,
        string origin,
        bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = port.HasValue ? new HostString(host, port.Value) : new HostString(host);
        if (!string.IsNullOrEmpty(origin))
        {
            context.Request.Headers.Origin = origin;
        }

        var actual = WebApplicationExtensions.IsAllowedWebSocketOrigin(
            context.Request,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task MediaPeaksEndpoint_PeaksLaneFull_Returns503WithRetryAfter()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["AudioLimits:MaxConcurrentPeakJobs"] = "1";
            options.Configuration["AudioLimits:MaxQueuedPeakJobs"] = "0";
            options.ConfigureTestServices = services =>
            {
                services.Replace(ServiceDescriptor.Singleton(sp => new WaveformPeaksService(
                    sp.GetRequiredService<AudioJobScheduler>(),
                    sp.GetRequiredService<AudioLimitsOptions>(),
                    async (_, buckets, _, innerCt) =>
                    {
                        started.TrySetResult();
                        await release.Task.WaitAsync(innerCt);
                        return Enumerable.Repeat((byte)7, buckets).ToArray();
                    })));
            };
        });

        var ct = TestContext.Current.CancellationToken;
        var clientA = factory.CreateNoRedirectClient();
        var clientB = factory.CreateNoRedirectClient();

        using var homeA = await clientA.GetAsync("/", ct);
        using var homeB = await clientB.GetAsync("/", ct);
        var keyA = factory.ReadGuestWorkspaceKey(homeA);
        var keyB = factory.ReadGuestWorkspaceKey(homeB);

        var wavBytes = AudioTestFiles.GetWaveBytes(seconds: 0.25);
        await factory.SeedWorkspaceFileAsync(keyA, "a.wav", wavBytes, ct);
        await factory.SeedWorkspaceFileAsync(keyB, "b.wav", wavBytes, ct);

        var taskA = clientA.GetAsync("/media/a.wav/peaks", ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        using var respB = await clientB.GetAsync("/media/b.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, respB.StatusCode);
        Assert.Equal("5", respB.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

        release.SetResult();
        using var respA = await taskA;
        Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
    }

    [Fact]
    public async Task UploadEndpoint_InvalidContentLength_DoesNotConsumeRateLimit()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["RateLimits:Upload:PermitLimit"] = "1";
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient();
        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var afToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(factory, home);

        for (var i = 0; i < 3; i++)
        {
            using var chunkedStream = new NonSeekableMemoryStream("chunked-data"u8.ToArray());
            using var chunkedContent = new StreamContent(chunkedStream);
            chunkedContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var chunkedReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload")
            {
                Content = chunkedContent
            };
            chunkedReq.Headers.TransferEncodingChunked = true;
            chunkedReq.Headers.Add("RequestVerificationToken", afToken);
            chunkedReq.Headers.Add("X-File-Name", "chunked.mp3");

            using var chunkedResp = await client.SendAsync(chunkedReq, ct);
            Assert.Equal(HttpStatusCode.LengthRequired, chunkedResp.StatusCode);
        }

        // First valid-length request spends the single upload permit and fails validation (400).
        using (var badContent = new ByteArrayContent("not-valid-audio"u8.ToArray()))
        {
            badContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var badReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = badContent };
            badReq.Headers.Add("RequestVerificationToken", afToken);
            badReq.Headers.Add("X-File-Name", "garbage.mp3");

            using var badResp = await client.SendAsync(badReq, ct);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // Second valid-length request is now rate-limited (429 with Retry-After).
        using (var limitedContent = new ByteArrayContent("not-valid-audio"u8.ToArray()))
        {
            limitedContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var limitedReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = limitedContent };
            limitedReq.Headers.Add("RequestVerificationToken", afToken);
            limitedReq.Headers.Add("X-File-Name", "garbage2.mp3");

            using var limitedResp = await client.SendAsync(limitedReq, ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, limitedResp.StatusCode);
            Assert.True(limitedResp.Headers.RetryAfter is not null);
        }
    }

    private sealed class NonSeekableMemoryStream(byte[] buffer) : MemoryStream(buffer)
    {
        public override bool CanSeek => false;
    }
}
