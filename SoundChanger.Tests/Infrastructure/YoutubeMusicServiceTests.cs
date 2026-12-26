using System.Net;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeMusicServiceTests
{
    [Fact]
    public async Task Search_DropsInvalidVideoIds()
    {
        using var youtube = StubYoutubeApiHttpFactory.CreateService(request =>
            StubYoutubeApiHttpFactory.JsonResponse(request.RequestUri!.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)
                ? """
                  { "items": [
                    { "id": { "videoId": "/evil.example" } },
                    { "id": { "videoId": "vid11111111\n" } },
                    { "id": { "videoId": "vid11111111" } }
                  ] }
                  """
                : """{ "items": [] }"""));
        using var container = CreateContainer(youtube, dailyBudgetUnits: 500);
        var page = await container.GetRequiredService<YoutubeMusicService>()
            .SearchTracksAsync("test", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("vid11111111", Assert.Single(page.Tracks).Id);
    }

    [Fact]
    public async Task GetLikedTracks_DropsInvalidVideoIds()
    {
        using var youtube = StubYoutubeApiHttpFactory.CreateService(_ => StubYoutubeApiHttpFactory.JsonResponse("""
            { "items": [
              { "id": "x&trackId=5", "snippet": { "categoryId": "10" } },
              { "id": "vid11111111", "snippet": { "categoryId": "10" } }
            ] }
            """));
        using var container = CreateAuthenticatedContainer(youtube);
        var page = await container.GetRequiredService<YoutubeMusicService>()
            .GetLikedTracksAsync("google:u1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("vid11111111", Assert.Single(page.Tracks).Id);
    }

    [Fact]
    public async Task SearchTracksAsync_CachesByNormalizedQueryAndPageToken_AndConsumesQuotaOnlyOnMiss()
    {
        var requests = new List<Uri>();
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            requests.Add(req.RequestUri!);
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/search", StringComparison.Ordinal))
            {
                return StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "nextPageToken": "PAGE_2",
                  "items": [
                    { "id": { "videoId": "vid11111111" }, "snippet": { "title": "Synth Track", "channelTitle": "Artist" } }
                  ]
                }
                """);
            }

            if (path.EndsWith("/videos", StringComparison.Ordinal))
            {
                return StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "items": [
                    { "id": "vid11111111", "snippet": { "title": "Synth Track", "channelId": "UC123456", "channelTitle": "Artist", "categoryId": "10" }, "contentDetails": { "duration": "PT3M10S" }, "statistics": { "viewCount": "5000" } }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var service = container.GetRequiredService<YoutubeMusicService>();
        var budget = container.GetRequiredService<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var first = await service.SearchTracksAsync("  LoFi   Beats ", maxResults: 10, pageToken: null, ct);
        var second = await service.SearchTracksAsync("lofi beats", maxResults: 10, pageToken: null, ct);

        Assert.Single(first.Tracks);
        Assert.Equal("PAGE_2", first.NextPageToken);
        Assert.Single(second.Tracks);
        Assert.Equal(1, requests.Count(r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)));
        Assert.Equal(100, budget.UnitsUsedToday);

        // Next page token misses cache and hits search.list once more.
        _ = await service.SearchTracksAsync("lofi beats", maxResults: 10, pageToken: "PAGE_2", ct);
        Assert.Equal(2, requests.Count(r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)));
        Assert.Equal(200, budget.UnitsUsedToday);
    }

    [Fact]
    public async Task SearchTracksAsync_CachesEmptyResultsAndRejectsOverlongQueries()
    {
        var searchCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
            {
                searchCalls++;
                return StubYoutubeApiHttpFactory.JsonResponse("""{ "items": [] }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var service = container.GetRequiredService<YoutubeMusicService>();
        var budget = container.GetRequiredService<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var first = await service.SearchTracksAsync("nonexistent-xyz", maxResults: 10, cancellationToken: ct);
        var second = await service.SearchTracksAsync("nonexistent-xyz", maxResults: 10, cancellationToken: ct);

        Assert.Empty(first.Tracks);
        Assert.Empty(second.Tracks);
        Assert.Equal(1, searchCalls);
        Assert.Equal(100, budget.UnitsUsedToday);

        var longQuery = new string('a', YoutubeApiOptions.MaxSearchQueryLength + 1);
        await Assert.ThrowsAsync<UserFacingException>(() =>
            service.SearchTracksAsync(longQuery, cancellationToken: ct));
        Assert.Equal(1, searchCalls);
    }

    [Fact]
    public async Task GetChannelTracksAsync_UsesUploadsPlaylistAndVideosListWithoutSearchList()
    {
        var requests = new List<Uri>();
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            requests.Add(req.RequestUri!);
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/playlistItems", StringComparison.Ordinal))
            {
                Assert.Contains("playlistId=UU_TEST_CHANNEL", req.RequestUri.Query, StringComparison.Ordinal);
                return StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "items": [
                    { "contentDetails": { "videoId": "musicLow111" } },
                    { "contentDetails": { "videoId": "nonMusic222" } },
                    { "contentDetails": { "videoId": "musicTop333" } }
                  ]
                }
                """);
            }

            if (path.EndsWith("/videos", StringComparison.Ordinal))
            {
                return StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "items": [
                    { "id": "musicLow111", "snippet": { "title": "Low Views", "channelId": "UC_TEST_CHANNEL", "channelTitle": "Band", "categoryId": "10" }, "contentDetails": { "duration": "PT3M00S" }, "statistics": { "viewCount": "100" } },
                    { "id": "nonMusic222", "snippet": { "title": "Vlog", "channelId": "UC_TEST_CHANNEL", "channelTitle": "Band", "categoryId": "22" }, "contentDetails": { "duration": "PT10M00S" }, "statistics": { "viewCount": "999999" } },
                    { "id": "musicTop333", "snippet": { "title": "Top Hit", "channelId": "UC_TEST_CHANNEL", "channelTitle": "Band", "categoryId": "10" }, "contentDetails": { "duration": "PT4M00S" }, "statistics": { "viewCount": "50000" } }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 100);
        var service = container.GetRequiredService<YoutubeMusicService>();
        var budget = container.GetRequiredService<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var tracks = await service.GetChannelTracksAsync("UC_TEST_CHANNEL", maxResults: 10, ct);

        Assert.Equal(2, tracks.Count);
        Assert.Equal("musicTop333", tracks[0].Id);
        Assert.Equal("musicLow111", tracks[1].Id);
        Assert.DoesNotContain(requests, r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal));
        Assert.Equal(0, budget.UnitsUsedToday);

        // Second call hits cache with zero extra HTTP requests.
        var cached = await service.GetChannelTracksAsync("UC_TEST_CHANNEL", maxResults: 10, ct);
        Assert.Equal(2, cached.Count);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task GetLikedTracksAsync_InvalidIdsDoNotCountTowardPageTarget()
    {
        var requests = 0;
        using var youtube = StubYoutubeApiHttpFactory.CreateService(request =>
        {
            requests++;
            if (request.RequestUri!.Query.Contains("pageToken=PAGE_2", StringComparison.Ordinal))
            {
                return StubYoutubeApiHttpFactory.JsonResponse("""
                    { "nextPageToken": "PAGE_3", "items": [
                      { "id": "vid22222222", "snippet": { "categoryId": "10" } }
                    ] }
                    """);
            }

            return StubYoutubeApiHttpFactory.JsonResponse("""
                { "nextPageToken": "PAGE_2", "items": [
                  { "id": "vid11111111", "snippet": { "categoryId": "10" } },
                  { "id": "/invalid", "snippet": { "categoryId": "10" } }
                ] }
                """);
        });
        using var container = CreateAuthenticatedContainer(youtube);
        var page = await container.GetRequiredService<YoutubeMusicService>()
            .GetLikedTracksAsync("google:u1", maxResults: 2, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal(["vid11111111", "vid22222222"], page.Tracks.Select(track => track.Id));
        Assert.Equal("PAGE_3", page.NextPageToken);
    }

    [Fact]
    public async Task GetLikedTracksAsync_SkipsNonMusicPagesUntilMinTracks()
    {
        var requests = new List<Uri>();
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            requests.Add(req.RequestUri!);
            if (!req.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (!req.RequestUri.Query.Contains("pageToken=PAGE_2", StringComparison.Ordinal))
            {
                return StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "nextPageToken": "PAGE_2",
                  "items": [
                    { "id": "pod11111111", "snippet": { "title": "Podcast", "channelId": "UC1", "channelTitle": "Host", "categoryId": "22" }, "contentDetails": { "duration": "PT40M00S" } }
                  ]
                }
                """);
            }

            var items = string.Join(",", Enumerable.Range(1, 12).Select(i =>
                $$"""{ "id": "mus{{i:00000000}}", "snippet": { "title": "Song {{i}}", "channelId": "UC2", "channelTitle": "Band", "categoryId": "10" }, "contentDetails": { "duration": "PT3M00S" } }"""));
            return StubYoutubeApiHttpFactory.JsonResponse($$"""{ "nextPageToken": "PAGE_3", "items": [{{items}}] }""");
        });

        using var container = CreateAuthenticatedContainer(ytService);
        var service = container.GetRequiredService<YoutubeMusicService>();

        var (tracks, nextPageToken) = await service.GetLikedTracksAsync(
            "google:u1",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Equal(12, tracks.Count);
        Assert.Equal("PAGE_3", nextPageToken);
    }

    [Fact]
    public async Task GetLikedTracksAsync_StopsAfterMaxPages()
    {
        var requestCount = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            if (!req.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            requestCount++;
            var nextToken = $"PAGE_{requestCount + 1}";
            return StubYoutubeApiHttpFactory.JsonResponse($$"""
            {
              "nextPageToken": "{{nextToken}}",
              "items": [
                { "id": "non{{requestCount:00000000}}", "snippet": { "title": "Vlog", "channelId": "UC1", "channelTitle": "Creator", "categoryId": "22" }, "contentDetails": { "duration": "PT10M00S" } }
              ]
            }
            """);
        });

        using var container = CreateAuthenticatedContainer(ytService);
        var service = container.GetRequiredService<YoutubeMusicService>();

        var (tracks, nextPageToken) = await service.GetLikedTracksAsync(
            "google:u1",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(4, requestCount);
        Assert.Empty(tracks);
        Assert.Equal("PAGE_5", nextPageToken);
    }

    [Fact]
    public async Task GetLikedTracksAsync_StopsAndClearsToken_WhenNextPageTokenDoesNotAdvance()
    {
        var requestCount = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            requestCount++;
            return StubYoutubeApiHttpFactory.JsonResponse("""
            {
              "nextPageToken": "STUCK_TOKEN",
              "items": [
                { "id": "non00000001", "snippet": { "title": "Vlog", "channelId": "UC1", "channelTitle": "Creator", "categoryId": "22" }, "contentDetails": { "duration": "PT10M00S" } }
              ]
            }
            """);
        });

        using var container = CreateAuthenticatedContainer(ytService);
        var service = container.GetRequiredService<YoutubeMusicService>();

        var (tracks, nextPageToken) = await service.GetLikedTracksAsync(
            "google:u1",
            pageToken: "STUCK_TOKEN",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, requestCount);
        Assert.Empty(tracks);
        Assert.Null(nextPageToken);
    }

    [Fact]
    public async Task GetLikedTracksAsync_SendsBearerHeader_NotAccessTokenQuery()
    {
        HttpRequestMessage? captured = null;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            captured = req;
            return StubYoutubeApiHttpFactory.JsonResponse("""{ "items": [] }""");
        });
        using var container = CreateAuthenticatedContainer(ytService);
        await container.GetRequiredService<YoutubeMusicService>()
            .GetLikedTracksAsync("google:u1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal("Bearer tok", captured.Headers.Authorization?.ToString());
        Assert.DoesNotContain("access_token", captured.RequestUri!.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetLikedTracksAsync_DoesNotSendVideoCategoryId()
    {
        Uri? capturedUri = null;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            capturedUri = req.RequestUri;
            return StubYoutubeApiHttpFactory.JsonResponse("""{ "items": [] }""");
        });

        using var container = CreateAuthenticatedContainer(ytService);
        var service = container.GetRequiredService<YoutubeMusicService>();

        _ = await service.GetLikedTracksAsync("google:u1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(capturedUri);
        Assert.Contains("myRating=like", capturedUri!.Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("videoCategoryId", capturedUri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetLikedTracksAsync_401_ClearsTokensAndThrowsReauth()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":401,"message":"Invalid Credentials","errors":[{"reason":"authError"}]}}""",
                HttpStatusCode.Unauthorized));

        using var container = CreateAuthenticatedContainer(ytService);
        var service = container.GetRequiredService<YoutubeMusicService>();
        var ct = TestContext.Current.CancellationToken;

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => service.GetLikedTracksAsync("google:u1", cancellationToken: ct));

        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonRevoked, ex.Reason);
        Assert.Equal(1, container.OAuthTokenStore.ClearCalls);
        Assert.False(await container.OAuthTokenStore.HasTokensAsync("google:u1", ct));
    }

    [Fact]
    public async Task GetLikedTracksAsync_403InsufficientPermissions_ThrowsReauthScope()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":403,"message":"Request had insufficient authentication scopes.","errors":[{"reason":"insufficientPermissions"}]}}""",
                HttpStatusCode.Forbidden));

        using var container = CreateAuthenticatedContainer(ytService);
        var service = container.GetRequiredService<YoutubeMusicService>();

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => service.GetLikedTracksAsync("google:u1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonScope, ex.Reason);
        Assert.Equal(1, container.OAuthTokenStore.ClearCalls);
        Assert.False(await container.OAuthTokenStore.HasTokensAsync("google:u1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SearchTracksAsync_Quota403_ShortCircuitsNextCalls()
    {
        var httpCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            httpCalls++;
            return StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":403,"message":"The request cannot be completed because you have exceeded your quota.","errors":[{"reason":"quotaExceeded"}]}}""",
                HttpStatusCode.Forbidden);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var service = container.GetRequiredService<YoutubeMusicService>();
        var ct = TestContext.Current.CancellationToken;

        var first = await Assert.ThrowsAsync<UserFacingException>(() =>
            service.SearchTracksAsync("synthwave", cancellationToken: ct));
        Assert.Contains("daily quota", first.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, httpCalls);

        // Subsequent search and channel calls fail fast without touching HTTP.
        await Assert.ThrowsAsync<UserFacingException>(() =>
            service.SearchTracksAsync("ambient", cancellationToken: ct));
        await Assert.ThrowsAsync<UserFacingException>(() =>
            service.GetChannelTracksAsync("UC_TEST_CHANNEL", cancellationToken: ct));
        Assert.Equal(1, httpCalls);
    }

    [Fact]
    public async Task SearchTracksAsync_KeyInvalid_ThrowsUserFacing()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":400,"message":"API key not valid.","errors":[{"reason":"keyInvalid"}]}}""",
                HttpStatusCode.BadRequest));

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var service = container.GetRequiredService<YoutubeMusicService>();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            service.SearchTracksAsync("rock", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(YoutubeApiErrors.UnavailableMessage, ex.Message);
    }

    [Fact]
    public async Task SearchTracksAsync_EnrichmentFailure_NotCachedForFullTtl()
    {
        var searchCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/search", StringComparison.Ordinal))
            {
                searchCalls++;
                return StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "items": [
                    { "id": { "videoId": "vid11111111" }, "snippet": { "title": "Synth Track", "channelTitle": "Artist" } }
                  ]
                }
                """);
            }

            if (path.EndsWith("/videos", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var container = CreateContainer(
            ytService,
            dailyBudgetUnits: 500,
            cache: new YoutubeSearchCache(emptyDuration: TimeSpan.Zero));

        var service = container.GetRequiredService<YoutubeMusicService>();
        var ct = TestContext.Current.CancellationToken;

        var first = await service.SearchTracksAsync("degraded query", cancellationToken: ct);
        var second = await service.SearchTracksAsync("degraded query", cancellationToken: ct);

        Assert.Single(first.Tracks);
        Assert.Null(first.Tracks[0].Duration);
        Assert.Single(second.Tracks);
        Assert.Equal(2, searchCalls);
    }

    [Fact]
    public void ToTrack_UsesMediumThumbnail_AndMaxresAsLarge()
    {
        var video = new Video
        {
            Id = "vid1",
            Snippet = new VideoSnippet
            {
                Title = "Track",
                ChannelTitle = "Artist",
                Thumbnails = new ThumbnailDetails
                {
                    Default__ = new Thumbnail { Url = "https://i.ytimg.com/vi/vid1/default.jpg" },
                    Medium = new Thumbnail { Url = "https://i.ytimg.com/vi/vid1/mqdefault.jpg" },
                    High = new Thumbnail { Url = "https://i.ytimg.com/vi/vid1/hqdefault.jpg" },
                    Standard = new Thumbnail { Url = "https://i.ytimg.com/vi/vid1/sddefault.jpg" },
                    Maxres = new Thumbnail { Url = "https://i.ytimg.com/vi/vid1/maxresdefault.jpg" }
                }
            }
        };

        var track = YoutubeMusicService.ToTrack(video);

        Assert.Equal("https://i.ytimg.com/vi/vid1/mqdefault.jpg", track.ThumbnailUrl);
        Assert.Equal("https://i.ytimg.com/vi/vid1/maxresdefault.jpg", track.LargeThumbnailUrl);
    }

    [Fact]
    public void ToTrack_NoMaxres_LargeFallsBackToStandardThenMedium()
    {
        var withStandard = YoutubeMusicService.ToTrack(new SearchResult
        {
            Id = new ResourceId { VideoId = "vid2" },
            Snippet = new SearchResultSnippet
            {
                Title = "Track 2",
                Thumbnails = new ThumbnailDetails
                {
                    Medium = new Thumbnail { Url = "https://i.ytimg.com/vi/vid2/mqdefault.jpg" },
                    Standard = new Thumbnail { Url = "https://i.ytimg.com/vi/vid2/sddefault.jpg" }
                }
            }
        });

        Assert.Equal("https://i.ytimg.com/vi/vid2/mqdefault.jpg", withStandard.ThumbnailUrl);
        Assert.Equal("https://i.ytimg.com/vi/vid2/sddefault.jpg", withStandard.LargeThumbnailUrl);

        var mediumOnly = YoutubeMusicService.ToTrack(new Video
        {
            Id = "vid3",
            Snippet = new VideoSnippet
            {
                Title = "Track 3",
                Thumbnails = new ThumbnailDetails
                {
                    Medium = new Thumbnail { Url = "https://i.ytimg.com/vi/vid3/mqdefault.jpg" },
                    High = new Thumbnail { Url = "https://i.ytimg.com/vi/vid3/hqdefault.jpg" }
                }
            }
        });

        Assert.Equal("https://i.ytimg.com/vi/vid3/mqdefault.jpg", mediumOnly.ThumbnailUrl);
        Assert.Equal("https://i.ytimg.com/vi/vid3/mqdefault.jpg", mediumOnly.LargeThumbnailUrl);
    }

    private static TestServiceContainer CreateAuthenticatedContainer(
        Google.Apis.YouTube.v3.YouTubeService ytService)
    {
        var container = CreateContainer(ytService, dailyBudgetUnits: 100)
            .WithUser(FakeUserContext.Authenticated("google:u1"));
        container.OAuthTokenStore.Seed(
            "google:u1",
            "tok",
            expiresAtUtc: container.Clock.GetUtcNow().AddHours(1));
        return container;
    }

    private static TestServiceContainer CreateContainer(
        Google.Apis.YouTube.v3.YouTubeService ytService,
        int dailyBudgetUnits,
        YoutubeSearchCache? cache = null) =>
        new TestServiceContainer().ConfigureServices(services =>
        {
            services.AddSingleton(Options.Create(new YoutubeApiOptions
            {
                ApiKey = "test-api-key",
                DailySearchQuotaUnits = dailyBudgetUnits
            }));
            services.AddSingleton(ytService);
            if (cache is not null)
            {
                services.AddSingleton(cache);
            }
            else
            {
                services.AddSingleton<YoutubeSearchCache>();
            }
            services.AddSingleton<YoutubeQuotaBudget>();
            services.AddSingleton<YoutubeMusicService>();
        });
}
