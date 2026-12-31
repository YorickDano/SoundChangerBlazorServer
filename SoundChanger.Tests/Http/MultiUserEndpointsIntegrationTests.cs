using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Hosting;
using SoundChanger.Tests.Testing.Http;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Http;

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
        Assert.Contains("\"ok\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task HealthEndpoint_DegradedExternalTools_ReturnsHttp200DegradedWithoutToolNames()
    {
        var ct = TestContext.Current.CancellationToken;
        var toolsAvailable = false;
        using var factory = new SoundChangerWebAppFactory(o =>
        {
            o.ConfigureTestServices = services =>
            {
                services.Replace(ServiceDescriptor.Singleton(sp =>
                {
                    var s = new ExternalToolsStatus(
                        sp.GetRequiredService<SoundChanger.Infrastructure.Options.ExternalToolsOptions>(),
                        sp.GetRequiredService<TimeProvider>(),
                        (_, _, _, _) => Task.FromResult(toolsAvailable),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ExternalToolsStatus>>());
                    s.SetMissingTools(["ffmpeg", "yt-dlp"]);
                    return s;
                }));
            };
        });

        using var client = factory.CreateNoRedirectClient(handleCookies: false);
        using var response = await client.GetAsync("/health", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("\"degraded\"", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ffmpeg", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("yt-dlp", body, StringComparison.OrdinalIgnoreCase);

        toolsAvailable = true;
        factory.Services.GetRequiredService<ExternalToolsStatus>().SetMissingTools([]);
        using var recovered = await client.GetAsync("/health", ct);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Contains("\"ok\"", await recovered.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PrivateEditSource_IsNeverServedEvenToItsOwner()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        using var owner = factory.CreateNoRedirectClient();
        var key = factory.ReadGuestWorkspaceKey(await owner.GetAsync("/", ct));
        await factory.SeedWorkspaceFileAsync(key, "private.source", [1, 2, 3], ct);
        using var response = await owner.GetAsync("/media/private.source", ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData("flac", "audio/flac")]
    [InlineData("webm", "audio/webm")]
    [InlineData("ogg", "audio/ogg")]
    [InlineData("m4a", "audio/mp4")]
    public async Task NativeSource_SupportsPrivateRangePlayback(string extension, string mime)
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        using var owner = factory.CreateNoRedirectClient();
        using var other = factory.CreateNoRedirectClient();
        var key = factory.ReadGuestWorkspaceKey(await owner.GetAsync("/", ct));
        await other.GetAsync("/", ct);
        var name = "audio." + extension;
        await factory.SeedWorkspaceFileAsync(key, name, [1, 2, 3, 4], ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/media/" + name);
        request.Headers.Range = new RangeHeaderValue(1, 2);
        using var response = await owner.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(mime, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 2, 3 }, await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/media/" + name, ct)).StatusCode);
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

        // Client A gets 200 with private, no-cache, ETag & nosniff.
        var mediaA = await clientA.GetAsync("/media/secret.mp3", ct);
        Assert.Equal(HttpStatusCode.OK, mediaA.StatusCode);
        Assert.Equal("audio/mpeg", mediaA.Content.Headers.ContentType?.MediaType);
        Assert.True(mediaA.Headers.CacheControl?.Private ?? false);
        Assert.True(mediaA.Headers.CacheControl?.NoCache ?? false);
        Assert.False(mediaA.Headers.CacheControl?.NoStore ?? false);
        Assert.NotNull(mediaA.Headers.ETag);
        Assert.Equal("nosniff", mediaA.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(mediaA.Headers.Contains("Content-Security-Policy"));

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

        // Guest A receives 200 OK with 3200 quantized bytes, private/no-cache, ETag & nosniff.
        var peaksA = await clientA.GetAsync("/media/sample.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.OK, peaksA.StatusCode);
        Assert.Equal("application/octet-stream", peaksA.Content.Headers.ContentType?.MediaType);
        Assert.True(peaksA.Headers.CacheControl?.Private ?? false);
        Assert.True(peaksA.Headers.CacheControl?.NoCache ?? false);
        Assert.False(peaksA.Headers.CacheControl?.NoStore ?? false);
        Assert.NotNull(peaksA.Headers.ETag);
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

    [FfmpegFact]
    public async Task MediaPeaksEndpoint_ScalesMp3PeaksByDuration_AndIgnoresClientBucketCount()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var factory = defaultFixture.Factory;
        using var client = factory.CreateNoRedirectClient();
        using var home = await client.GetAsync("/", ct);
        var key = factory.ReadGuestWorkspaceKey(home);
        var mp3 = await FfmpegTestHelpers.CreateMp3FromWaveAsync(dir.RootPath, "long.mp3", 30, ct);
        await factory.SeedWorkspaceFileAsync(key, "long.mp3", await File.ReadAllBytesAsync(mp3, ct), ct);

        var peaks = await client.GetByteArrayAsync("/media/long.mp3/peaks?buckets=64", ct);
        // MP3 encoder padding can extend the probed duration slightly.
        Assert.InRange(peaks.Length, 6_000, 6_020);
        Assert.Equal(peaks, await client.GetByteArrayAsync("/media/long.mp3/peaks", ct));
    }

    [Fact]
    public async Task MediaEndpoint_IfNoneMatch_Returns304_AndNotFoundKeepsNoStore()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient();

        using var home = await client.GetAsync("/", ct);
        var key = factory.ReadGuestWorkspaceKey(home);
        await factory.SeedWorkspaceFileAsync(key, "cached.mp3", [1, 2, 3, 4], ct);

        using var first = await client.GetAsync("/media/cached.mp3", ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotNull(first.Headers.ETag);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/media/cached.mp3");
        conditional.Headers.IfNoneMatch.Add(first.Headers.ETag);
        using var second = await client.SendAsync(conditional, ct);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Equal(first.Headers.ETag, second.Headers.ETag);
        Assert.True(second.Headers.CacheControl?.Private ?? false);
        Assert.True(second.Headers.CacheControl?.NoCache ?? false);

        using var badRange = new HttpRequestMessage(HttpMethod.Get, "/media/cached.mp3");
        badRange.Headers.Range = new RangeHeaderValue(99999, 100000);
        using var rangeError = await client.SendAsync(badRange, ct);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, rangeError.StatusCode);
        Assert.True(rangeError.Headers.CacheControl?.Private ?? false);
        Assert.True(rangeError.Headers.CacheControl?.NoStore ?? false);

        using var missing = await client.GetAsync("/media/missing.mp3", ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.True(missing.Headers.CacheControl?.Private ?? false);
        Assert.True(missing.Headers.CacheControl?.NoStore ?? false);
    }

    [Fact]
    public async Task MediaPeaksEndpoint_IfNoneMatch_Returns304WithoutRunningExtractor()
    {
        var extractorCalls = 0;
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.ConfigureTestServices = services =>
            {
                services.Replace(ServiceDescriptor.Singleton(sp => new WaveformPeaksService(
                    sp.GetRequiredService<AudioJobScheduler>(),
                    sp.GetRequiredService<AudioLimitsOptions>(),
                    (_, _, _, _) =>
                    {
                        Interlocked.Increment(ref extractorCalls);
                        return Task.FromResult(Enumerable.Repeat((byte)5, SoundChanger.Core.Audio.WaveformPeaksExtractor.DefaultBucketCount).ToArray());
                    })));
            };
        });

        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient();
        using var home = await client.GetAsync("/", ct);
        var key = factory.ReadGuestWorkspaceKey(home);
        await factory.SeedWorkspaceFileAsync(key, "wave.wav", AudioTestFiles.GetWaveBytes(seconds: 0.25), ct);

        using var first = await client.GetAsync("/media/wave.wav/peaks", ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotNull(first.Headers.ETag);
        Assert.Equal(1, extractorCalls);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/media/wave.wav/peaks");
        conditional.Headers.IfNoneMatch.Add(first.Headers.ETag);
        using var second = await client.SendAsync(conditional, ct);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Equal(first.Headers.ETag, second.Headers.ETag);
        Assert.True(second.Headers.CacheControl?.Private ?? false);
        Assert.True(second.Headers.CacheControl?.NoCache ?? false);
        Assert.Equal(1, extractorCalls);

        using var wildcard = new HttpRequestMessage(HttpMethod.Get, "/media/wave.wav/peaks");
        wildcard.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        using var wildcardResp = await client.SendAsync(wildcard, ct);
        Assert.Equal(HttpStatusCode.NotModified, wildcardResp.StatusCode);
        Assert.Equal(first.Headers.ETag, wildcardResp.Headers.ETag);
        Assert.Equal(1, extractorCalls);
    }

    [Fact]
    public async Task Logout_WhenCutoffWriteFails_ClearsLocalCookiesAndWarnsWithoutLoggingSecrets()
    {
        const string userId = "google:logout-failure";
        const string email = "owner@example.com";
        var ct = TestContext.Current.CancellationToken;
        using var logs = new CapturingLoggerFactory();
        var cutoffs = Substitute.For<ISessionCutoffStore>();
        cutoffs.RevokeAllAsync(userId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("private-db-path")));
        await using var factory = new SoundChangerWebAppFactory(o =>
            o.ConfigureTestServices = services => services.AddSingleton(cutoffs).AddSingleton<ILoggerFactory>(logs));
        using var client = factory.CreateNoRedirectClient().WithTestUser(userId, email);
        using var home = await client.GetAsync("/", ct);
        using var logout = await client.PostWithAntiforgeryAsync(
            factory, "/auth/logout", home, userId, email, cancellationToken: ct);

        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        logout.AssertLocalSignOut();
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(LogRedaction.Summarize(userId)));
        Assert.Null(error.Exception);
        Assert.DoesNotContain(userId, error.Message);
        Assert.DoesNotContain("private-db-path", error.Message);

        using var anonymous = factory.CreateNoRedirectClient();
        using var warning = await anonymous.GetAsync(logout.Headers.Location, ct);
        var body = await warning.Content.ReadAsStringAsync(ct);
        Assert.Contains("other devices", body, StringComparison.OrdinalIgnoreCase);
        var reference = QueryHelpers.ParseQuery(warning.RequestMessage!.RequestUri!.Query)["ref"].ToString();
        Assert.Matches("^[0-9a-f]{8}$", reference);
        Assert.Contains(reference, error.Message);
        Assert.Contains(reference, body);
    }

    [Fact]
    public async Task Logout_CrossSiteAnonymousForm_DoesNotExpireAuthCookie()
    {
        using var client = defaultFixture.Factory.CreateNoRedirectClient(handleCookies: false);
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
        using var logout = await client.PostAsync("/auth/logout", new FormUrlEncodedContent([]), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/", logout.Headers.Location?.OriginalString);
        Assert.False(logout.Headers.Contains("Clear-Site-Data"));
        Assert.DoesNotContain(logout.Headers, h => h.Key == "Set-Cookie" && h.Value.Any(c => c.Contains("sc_auth=")));
    }

    [Fact]
    public async Task Logout_AnonymousMismatchedForm_RedirectsAndPreservesGuestWorkspace()
    {
        var factory = defaultFixture.Factory;
        using var client = factory.CreateNoRedirectClient();
        var ct = TestContext.Current.CancellationToken;
        using var home = await client.GetAsync("/", ct);
        using var logout = await client.PostWithAntiforgeryAsync(
            factory, "/auth/logout", home, "google:previous", "previous@example.com", cancellationToken: ct);
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/", logout.Headers.Location?.OriginalString);
        Assert.False(logout.Headers.Contains("Clear-Site-Data"));
        Assert.False(logout.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Logout_SendsClearSiteDataCache()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient().WithTestUser("google:logout-cache", "logout@example.com");

        using var home = await client.GetAsync("/", ct);
        using var logout = await client.PostWithAntiforgeryAsync(
            factory,
            "/auth/logout",
            home,
            "google:logout-cache",
            "logout@example.com",
            cancellationToken: ct);

        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("\"cache\"", Assert.Single(logout.Headers.GetValues("Clear-Site-Data")));
    }

    [Fact]
    public async Task YoutubeConnect_ChallengesYoutubeConsentScheme()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        var userId = $"google:alice-{Guid.NewGuid():N}";
        var client = factory.CreateNoRedirectClient().WithTestUser(userId, "alice@example.com");

        using var home = await client.GetAsync("/", ct);
        var connectResp = await client.PostWithAntiforgeryAsync(factory, "/auth/youtube/connect", home, userId, "alice@example.com", cancellationToken: ct);
        Assert.Equal(HttpStatusCode.Redirect, connectResp.StatusCode);

        var location = connectResp.Headers.Location!;
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("true", query["include_granted_scopes"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal($"openid {YoutubeScopes.ReadOnly}", query["scope"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal("alice@example.com", query["login_hint"]);
        Assert.False(string.IsNullOrWhiteSpace(query["state"]));
        Assert.Contains(connectResp.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(AuthConstants.GetYoutubeCorrelationCookieName(factory.IsDevelopment), StringComparison.Ordinal));
    }

    [Fact]
    public async Task YoutubeConsent_EndToEndCallback_StoresTokensWithoutIssuingAuthCookie_AndRejectsReplay()
    {
        var tokenCalls = 0;
        var signInBackchannel = CreateGoogleBackchannel("alice-sub", "alice@example.com");
        var ytBackchannel = CreateGoogleBackchannel(
            "alice-sub",
            "alice@example.com",
            grantedScope: $"openid {YoutubeScopes.ReadOnly}",
            onTokenRequest: () => Interlocked.Increment(ref tokenCalls));

        await using var factory = CreateGoogleOAuthFactory(signInBackchannel, ytBackchannel);
        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient();
        var authCookieBefore = await SignInWithGoogleAsync(client, ct);
        Assert.False(string.IsNullOrWhiteSpace(authCookieBefore));

        // Start consent challenge.
        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var connectResp = await client.PostWithAntiforgeryAsync(factory, "/auth/youtube/connect", home, "google:alice-sub", "alice@example.com", cancellationToken: ct);
        Assert.Equal(HttpStatusCode.Redirect, connectResp.StatusCode);
        var state = QueryHelpers.ParseQuery(connectResp.Headers.Location!.Query)["state"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(state));

        // First callback succeeds, stores tokens, and never touches sc_auth or sc_ws.
        var callback1 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback1.StatusCode);
        Assert.Equal("/youtubemusic?auth=ok", callback1.Headers.Location?.ToString());
        Assert.Equal(1, tokenCalls);
        if (callback1.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            Assert.DoesNotContain(setCookies, c => c.StartsWith($"{AuthConstants.GetAuthCookieName(factory.IsDevelopment)}=", StringComparison.Ordinal));
            Assert.DoesNotContain(setCookies, c => c.StartsWith($"{AuthConstants.GetGuestWorkspaceCookieName(factory.IsDevelopment)}=", StringComparison.Ordinal));
        }

        var tokenStore = factory.Services.GetRequiredService<IOAuthTokenStore>();
        var saved = await tokenStore.GetTokensAsync("google:alice-sub", ct);
        Assert.NotNull(saved);
        Assert.Equal("yt-live-tok", saved.AccessToken);
        Assert.Equal("yt-live-ref", saved.RefreshToken);

        // Replay of the same callback URL fails because correlation cookie was cleared.
        var callback2 = await client.GetAsync($"/oauthcallback?code=good-code&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback2.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", callback2.Headers.Location?.ToString());
        Assert.Equal(1, tokenCalls);

        // Forged callback with garbage state fails with reason=state and zero token calls.
        var forged = await client.GetAsync("/oauthcallback?code=x&state=garbage", ct);
        Assert.Equal(HttpStatusCode.Redirect, forged.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", forged.Headers.Location?.ToString());
        Assert.Equal(1, tokenCalls);

        // Forged callback with error=access_denied and garbage state still reports state (no oracle).
        var forgedError = await client.GetAsync("/oauthcallback?error=access_denied&state=garbage", ct);
        Assert.Equal(HttpStatusCode.Redirect, forgedError.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", forgedError.Headers.Location?.ToString());
        Assert.Equal(1, tokenCalls);

        // User cancelling consent with a valid state maps to reason=denied.
        var cancelChallenge = await client.PostWithAntiforgeryAsync(factory, "/auth/youtube/connect", home, "google:alice-sub", "alice@example.com", cancellationToken: ct);
        var cancelState = QueryHelpers.ParseQuery(cancelChallenge.Headers.Location!.Query)["state"].ToString();
        var cancelled = await client.GetAsync($"/oauthcallback?error=access_denied&state={Uri.EscapeDataString(cancelState)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=denied", cancelled.Headers.Location?.ToString());
        Assert.Equal(1, tokenCalls);
    }

    [Theory]
    [InlineData("alice-sub", "openid", OAuthCallbackFeedback.ReasonScope)]
    [InlineData("other-sub", $"openid {YoutubeScopes.ReadOnly}", OAuthCallbackFeedback.ReasonAccount)]
    public async Task YoutubeConsent_EndToEndCallback_RejectsMissingScopeOrWrongAccount_AndRevokes(
        string userInfoId,
        string grantedScope,
        string expectedReason)
    {
        var revokeCalls = 0;
        var signInBackchannel = CreateGoogleBackchannel("alice-sub", "alice@example.com");
        var ytBackchannel = CreateGoogleBackchannel(userInfoId, "other@example.com", grantedScope);

        await using var factory = CreateGoogleOAuthFactory(
            signInBackchannel,
            ytBackchannel,
            configureServices: services =>
                services.Replace(ServiceDescriptor.Singleton<Google.Apis.Auth.OAuth2.Flows.IAuthorizationCodeFlow>(_ =>
                    Testing.Fakes.StubGoogleAuthFlowFactory.Create(_ =>
                    {
                        Interlocked.Increment(ref revokeCalls);
                        return HttpTestResponses.Status(HttpStatusCode.OK);
                    }))));

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient();
        await SignInWithGoogleAsync(client, ct);

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var connectResp = await client.PostWithAntiforgeryAsync(factory, "/auth/youtube/connect", home, "google:alice-sub", "alice@example.com", cancellationToken: ct);
        Assert.Equal(HttpStatusCode.Redirect, connectResp.StatusCode);
        var state = QueryHelpers.ParseQuery(connectResp.Headers.Location!.Query)["state"].ToString();

        var callback = await client.GetAsync($"/oauthcallback?code=code-1&state={Uri.EscapeDataString(state)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal($"/youtubemusic?auth=failed&reason={expectedReason}", callback.Headers.Location?.ToString());
        Assert.Equal(1, revokeCalls);

        var tokenStore = factory.Services.GetRequiredService<IOAuthTokenStore>();
        Assert.False(await tokenStore.HasTokensAsync("google:alice-sub", ct));
    }

    [Fact]
    public async Task GoogleSignIn_EndToEnd_RejectsNonAllowlistedEmail_WithoutIssuingAuthCookie()
    {
        var backchannel = CreateGoogleBackchannel("intruder-1", "intruder@example.com");
        await using var factory = CreateGoogleOAuthFactory(
            backchannel,
            backchannel,
            configureOptions: options => options.Configuration["Access:AllowedEmails:0"] = "owner@example.com");

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient();

        var loginResp = await client.GetAsync("/auth/google/login", ct);
        var loginState = QueryHelpers.ParseQuery(loginResp.Headers.Location!.Query)["state"].ToString();
        var callback = await client.GetAsync($"/signin-google?code=c&state={Uri.EscapeDataString(loginState)}", ct);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/auth/denied", callback.Headers.Location?.ToString());
        if (callback.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            Assert.DoesNotContain(setCookies, c => c.StartsWith($"{AuthConstants.GetAuthCookieName(factory.IsDevelopment)}=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task YoutubeConnect_Unconfigured_RedirectsWithConfigReason()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["Google:ClientId"] = string.Empty;
            options.Configuration["Google:ClientSecret"] = string.Empty;
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient().WithTestUser("google:alice", "alice@example.com");
        using var home = await client.GetAsync("/", ct);
        var resp = await client.PostWithAntiforgeryAsync(factory, "/auth/youtube/connect", home, "google:alice", "alice@example.com", cancellationToken: ct);

        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/youtubemusic?auth=failed&reason=config", resp.Headers.Location?.ToString());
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
    public async Task Login_WithoutGoogleScheme_RequireSignInOff_RedirectsToAuthError()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.UseTestHeaderAuth = false;
            options.Configuration["Access:RequireSignIn"] = "false";
            options.Configuration["Google:ClientId"] = string.Empty;
            options.Configuration["Google:ClientSecret"] = string.Empty;
        });

        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateNoRedirectClient(handleCookies: false);

        var loginResp = await client.GetAsync("/auth/google/login", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        Assert.Equal("/auth/error?reason=unconfigured", loginResp.Headers.Location?.ToString());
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
        Assert.True(denied.Headers.Contains("Content-Security-Policy"));
        Assert.Equal("DENY", Assert.Single(denied.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("nosniff", Assert.Single(denied.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("same-origin", Assert.Single(denied.Headers.GetValues("Cross-Origin-Opener-Policy")));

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
    public async Task UploadEndpoint_RejectsBeforeWritingWhenDiskHeadroomExceedsFreeSpace()
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
            options.Configuration["AudioLimits:MinFreeDiskMegabytes"] = "1000000000");
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient();
        using var home = await client.GetAsync("/", ct);
        var token = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(factory, home);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/media/upload")
        {
            Content = new ByteArrayContent(AudioTestFiles.GetWaveBytes(0.5))
        };
        request.Headers.Add("RequestVerificationToken", token);
        request.Headers.Add("X-File-Name", "track.wav");
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("storage is full", await response.Content.ReadAsStringAsync(ct));
        Assert.Empty(Directory.EnumerateFiles(factory.AudioRootPath, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UploadEndpoint_RejectsMissingAntiforgery()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient();

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);

        using var noAfResp = await PostUploadAsync(client, "track.wav", antiforgeryToken: null, ct);
        Assert.Equal(HttpStatusCode.BadRequest, noAfResp.StatusCode);
    }

    [Fact]
    public async Task UploadEndpoint_RejectsOversizedBody()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var tightFactory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["AudioLimits:MaxUploadMegabytes"] = "0.001";
        });
        using var tightClient = tightFactory.CreateNoRedirectClient();
        using var tightHome = await tightClient.GetAsync("/", ct);
        var tightAfToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(tightFactory, tightHome);

        using var oversizedResp = await PostUploadAsync(tightClient, "big.wav", tightAfToken, ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedResp.StatusCode);
    }

    [FfmpegFact]
    public async Task UploadEndpoint_SavesValidWav()
    {
        var factory = defaultFixture.Factory;
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient();

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var afToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(factory, home);

        using var validResp = await PostUploadAsync(client, "my%20track.wav", afToken, ct);
        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        var body = await validResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("trackId", body, StringComparison.Ordinal);
    }

    [FfmpegFact]
    public async Task UploadEndpoint_TraversalFileName_StaysInsideWorkspace()
    {
        await using var factory = new SoundChangerWebAppFactory();
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateNoRedirectClient();

        using var home = await client.GetAsync("/", ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var workspaceKey = factory.ReadGuestWorkspaceKey(home);
        var afToken = HttpClientTestExtensions.GenerateAntiforgeryRequestToken(factory, home);

        var parentRoot = Path.GetDirectoryName(factory.AudioRootPath)!;
        var beforeFiles = Directory.GetFiles(parentRoot, "*", SearchOption.AllDirectories)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var resp = await PostUploadAsync(client, "..%2F..%2Fevil.wav", afToken, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var workspaceDir = Path.GetFullPath(Path.Combine(factory.AudioRootPath, workspaceKey)) + Path.DirectorySeparatorChar;
        var addedFiles = Directory.GetFiles(parentRoot, "*", SearchOption.AllDirectories)
            .Where(f => !beforeFiles.Contains(f))
            .ToList();

        Assert.NotEmpty(addedFiles);
        Assert.All(addedFiles, f => Assert.StartsWith(workspaceDir, Path.GetFullPath(f), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(addedFiles, f => Path.GetFileName(f).StartsWith("evil", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<HttpResponseMessage> PostUploadAsync(
        HttpClient client,
        string fileNameHeader,
        string? antiforgeryToken,
        CancellationToken ct)
    {
        using var content = new ByteArrayContent(AudioTestFiles.GetWaveBytes(seconds: 0.5));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = content };
        if (antiforgeryToken is not null)
        {
            request.Headers.Add("RequestVerificationToken", antiforgeryToken);
        }

        request.Headers.Add("X-File-Name", fileNameHeader);
        return await client.SendAsync(request, ct);
    }

    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("https://localhost/")]
    public async Task ProductionMode_UsesHostPrefixAndSecureFlagOnGuestCookie(string url)
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.UseTestHeaderAuth = false;
        });

        using var client = factory.CreateNoRedirectClient(handleCookies: false);
        using var home = await client.GetAsync(url, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var setCookies = home.Headers.GetValues("Set-Cookie").ToArray();
        var guestCookie = Assert.Single(setCookies, c => c.StartsWith($"{AuthConstants.HostPrefix}{AuthConstants.GuestWorkspaceCookieName}=", StringComparison.Ordinal));
        Assert.Contains("Secure", guestCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HttpOnly", guestCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(setCookies, c => c.StartsWith($"{AuthConstants.AntiforgeryCookieName}=", StringComparison.Ordinal));
        var antiforgery = Assert.Single(setCookies, c => c.StartsWith("__Host-sc_af=", StringComparison.Ordinal));
        Assert.Contains("Secure", antiforgery, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", antiforgery, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", antiforgery, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://extra.example:443")]
    [InlineData("https://extra.example:443/")]
    public async Task WebSocketOriginGuard_BlocksCrossOrigin_AndAllowsNormalizedConfiguredAndSameOrigin(string allowedOrigin)
    {
        await using var factory = new SoundChangerWebAppFactory(options =>
        {
            options.Configuration["WebSockets:AllowedOrigins:0"] = allowedOrigin;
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
                    async (_, _, _, innerCt) =>
                    {
                        started.TrySetResult();
                        await release.Task.WaitAsync(innerCt);
                        return Enumerable.Repeat((byte)7, SoundChanger.Core.Audio.WaveformPeaksExtractor.DefaultBucketCount).ToArray();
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

        // First valid-length request spends the single upload permit and fails validation (422).
        using (var badContent = new ByteArrayContent("not-valid-audio"u8.ToArray()))
        {
            badContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var badReq = new HttpRequestMessage(HttpMethod.Post, "/media/upload") { Content = badContent };
            badReq.Headers.Add("RequestVerificationToken", afToken);
            badReq.Headers.Add("X-File-Name", "garbage.mp3");

            using var badResp = await client.SendAsync(badReq, ct);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badResp.StatusCode);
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

    private static FakeHttpMessageHandler CreateGoogleBackchannel(
        string userId,
        string email,
        string grantedScope = "openid email profile",
        Action? onTokenRequest = null) =>
        new(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                onTokenRequest?.Invoke();
                return HttpTestResponses.Json(
                    $$"""{"access_token":"yt-live-tok","refresh_token":"yt-live-ref","expires_in":3600,"token_type":"Bearer","scope":"{{grantedScope}}"}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/userinfo", StringComparison.Ordinal))
            {
                return HttpTestResponses.Json(
                    $$"""{"id":"{{userId}}","email":"{{email}}","name":"Test User","verified_email":true}""");
            }

            return HttpTestResponses.Status(HttpStatusCode.NotFound);
        });

    private static SoundChangerWebAppFactory CreateGoogleOAuthFactory(
        HttpMessageHandler signInBackchannel,
        HttpMessageHandler youtubeBackchannel,
        Action<WebAppFactoryOptions>? configureOptions = null,
        Action<IServiceCollection>? configureServices = null) =>
        new(options =>
        {
            options.UseTestHeaderAuth = false;
            options.Configuration["Google:ClientId"] = "test-client";
            options.Configuration["Google:ClientSecret"] = "test-secret";
            configureOptions?.Invoke(options);
            options.ConfigureTestServices = services =>
            {
                services.Configure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, o => o.BackchannelHttpHandler = signInBackchannel);
                services.Configure<GoogleOptions>(AuthConstants.YoutubeConsentScheme, o => o.BackchannelHttpHandler = youtubeBackchannel);
                configureServices?.Invoke(services);
            };
        });

    private static async Task<string> SignInWithGoogleAsync(HttpClient client, CancellationToken ct)
    {
        var loginResp = await client.GetAsync("/auth/google/login", ct);
        Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
        var loginState = QueryHelpers.ParseQuery(loginResp.Headers.Location!.Query)["state"].ToString();
        var signInCallback = await client.GetAsync($"/signin-google?code=login-code&state={Uri.EscapeDataString(loginState)}", ct);
        Assert.Equal(HttpStatusCode.Redirect, signInCallback.StatusCode);
        var (_, authCookie) = HttpClientTestExtensions.ParseSetCookie(signInCallback, $"{AuthConstants.GetAuthCookieName(isDevelopment: false)}=");
        return authCookie;
    }

    private sealed class NonSeekableMemoryStream(byte[] buffer) : MemoryStream(buffer)
    {
        public override bool CanSeek => false;
    }
}
