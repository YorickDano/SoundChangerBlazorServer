using System.Net;
using Google.Apis.YouTube.v3.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.Infrastructure;

public class YoutubeCatalogTests
{
    [Theory]
    [InlineData(YoutubeSearchScope.Video)]
    [InlineData(YoutubeSearchScope.Music)]
    public async Task SearchAsync_DirectUrl_UsesVideosList_ForBothScopes(YoutubeSearchScope scope)
    {
        var requests = new List<Uri>();
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            requests.Add(req.RequestUri!);
            return req.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal)
                ? StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "items": [
                    {
                      "id": "dQw4w9WgXcQ",
                      "snippet": { "title": "Direct Hit", "channelTitle": "Channel", "liveBroadcastContent": "none" },
                      "contentDetails": { "duration": "PT3M33S" }
                    }
                  ]
                }
                """)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 100);
        var catalog = container.Create<YoutubeCatalog>();
        var budget = container.Get<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var (first, nextPage) = await catalog.SearchAsync("youtu.be/dQw4w9WgXcQ?t=10", scope, ct: ct);
        var second = await catalog.GetVideoAsync("dQw4w9WgXcQ", ct);

        var track = Assert.Single(first);
        Assert.Null(nextPage);
        Assert.Equal("dQw4w9WgXcQ", track.Id);
        Assert.Equal("Direct Hit", track.Title);
        Assert.Equal(TimeSpan.FromSeconds(213), track.Duration);
        Assert.NotNull(second);
        Assert.Equal("Direct Hit", second.Title);
        Assert.Single(requests); // second call hit cache
        Assert.DoesNotContain(requests, r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal));
        Assert.Equal(0, budget.UnitsUsedToday);
    }

    [Fact]
    public async Task SearchAsync_OverlongQuery_ThrowsBeforeAnyHttpOrCacheKey()
    {
        var httpCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();
        var longQuery = new string('a', YoutubeApiOptions.MaxSearchQueryLength + 1);

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.SearchAsync(longQuery, YoutubeSearchScope.Video, ct: TestContext.Current.CancellationToken));

        Assert.Contains("too long", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task SearchAsync_VideoAndMusic_UseDifferentCacheEntries()
    {
        var searchQueries = new List<string>();
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/search", StringComparison.Ordinal))
            {
                searchQueries.Add(req.RequestUri.Query);
                var isMusic = req.RequestUri.Query.Contains("videoCategoryId=10", StringComparison.Ordinal);
                return StubYoutubeApiHttpFactory.JsonResponse(isMusic
                    ? """{ "items": [{ "id": { "videoId": "mus11111111" }, "snippet": { "title": "Music Hit" } }] }"""
                    : """{ "items": [{ "id": { "videoId": "vid11111111" }, "snippet": { "title": "Video Hit" } }] }""");
            }

            return StubYoutubeApiHttpFactory.JsonResponse("""{ "items": [] }""");
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var videoResults = await catalog.SearchAsync("synthwave", YoutubeSearchScope.Video, ct: ct);
        var musicResults = await catalog.SearchAsync("synthwave", YoutubeSearchScope.Music, ct: ct);

        Assert.Equal("vid11111111", Assert.Single(videoResults.Tracks).Id);
        Assert.Equal("mus11111111", Assert.Single(musicResults.Tracks).Id);
        Assert.Equal(2, searchQueries.Count);
        Assert.Contains("maxResults=10", searchQueries[0], StringComparison.Ordinal);
        Assert.Contains("maxResults=25", searchQueries[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_DropsInvalidVideoIds()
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
        var page = await container.Create<YoutubeCatalog>()
            .SearchAsync("test", YoutubeSearchScope.Music, ct: TestContext.Current.CancellationToken);
        Assert.Equal("vid11111111", Assert.Single(page.Tracks).Id);
    }

    [Fact]
    public async Task SearchAsync_CachesByNormalizedQueryAndPageToken_AndConsumesQuotaOnlyOnMiss()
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
        var catalog = container.Create<YoutubeCatalog>();
        var budget = container.Get<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var first = await catalog.SearchAsync("  LoFi   Beats ", YoutubeSearchScope.Music, pageToken: null, ct);
        var second = await catalog.SearchAsync("lofi beats", YoutubeSearchScope.Music, pageToken: null, ct);

        Assert.Single(first.Tracks);
        Assert.Equal(TimeSpan.FromSeconds(190), first.Tracks[0].Duration);
        Assert.Equal("PAGE_2", first.NextPageToken);
        Assert.Single(second.Tracks);
        Assert.Equal(1, requests.Count(r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)));
        Assert.Equal(100, budget.UnitsUsedToday);

        _ = await catalog.SearchAsync("lofi beats", YoutubeSearchScope.Music, pageToken: "PAGE_2", ct);
        Assert.Equal(2, requests.Count(r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal)));
        Assert.Equal(200, budget.UnitsUsedToday);
    }

    [Fact]
    public async Task SearchAsync_FreeTextConsumesSearchBudgetAndCachesEmptyResults()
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
        var catalog = container.Create<YoutubeCatalog>();
        var budget = container.Get<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var first = await catalog.SearchAsync("nothing-matches-here", YoutubeSearchScope.Video, ct: ct);
        var second = await catalog.SearchAsync("nothing-matches-here", YoutubeSearchScope.Video, ct: ct);

        Assert.Empty(first.Tracks);
        Assert.Empty(second.Tracks);
        Assert.Equal(1, searchCalls);
        Assert.Equal(100, budget.UnitsUsedToday);
    }

    [Fact]
    public async Task SearchAsync_EnrichmentFailure_NotCachedForFullTtl()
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

        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var first = await catalog.SearchAsync("degraded query", YoutubeSearchScope.Music, ct: ct);
        var second = await catalog.SearchAsync("degraded query", YoutubeSearchScope.Music, ct: ct);

        Assert.Single(first.Tracks);
        Assert.Null(first.Tracks[0].Duration);
        Assert.Single(second.Tracks);
        Assert.Equal(2, searchCalls);
    }

    [Fact]
    public async Task SearchAsync_EnrichmentFailure_LogsRedactedReasonWithoutRawException()
    {
        const string secretKey = "AIzaSy-secret-enrichment-key";
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/search", StringComparison.Ordinal))
            {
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
                throw new HttpRequestException($"Upstream failed for key={secretKey}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var loggerFactory = new CapturingLoggerFactory();
        using var container = CreateContainer(ytService, dailyBudgetUnits: 500)
            .Replace<ILoggerFactory>(loggerFactory)
            .Replace(loggerFactory.CreateLogger<YoutubeCatalog>());

        var catalog = container.Create<YoutubeCatalog>();
        var page = await catalog.SearchAsync("synthwave", YoutubeSearchScope.Music, ct: TestContext.Current.CancellationToken);

        Assert.Single(page.Tracks);
        var warning = Assert.Single(loggerFactory.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("Skipping optional metadata enrichment", StringComparison.Ordinal));
        Assert.Null(warning.Exception);
        Assert.DoesNotContain(secretKey, warning.Message, StringComparison.Ordinal);
        Assert.Contains("HttpRequestException: len=", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_Quota403_ShortCircuitsNextCalls()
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
        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var first = await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.SearchAsync("synthwave", YoutubeSearchScope.Music, ct: ct));
        Assert.Contains("daily quota", first.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, httpCalls);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.SearchAsync("ambient", YoutubeSearchScope.Video, ct: ct));
        await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.GetChannelTracksAsync("UC_TEST_CHANNEL", ct: ct));
        Assert.Equal(1, httpCalls);
    }

    [Fact]
    public async Task SearchAsync_KeyInvalid_ThrowsUserFacing()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """
                {
                  "error": {
                    "code": 400,
                    "message": "API key not valid. Please pass a valid API key.",
                    "errors": [{"message":"API key not valid. Please pass a valid API key.","domain":"global","reason":"badRequest"}],
                    "status": "INVALID_ARGUMENT",
                    "details": [{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID","domain":"googleapis.com"}]
                  }
                }
                """,
                HttpStatusCode.BadRequest));

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.SearchAsync("rock", YoutubeSearchScope.Music, ct: TestContext.Current.CancellationToken));

        Assert.Equal(YoutubeApiErrors.UnavailableMessage, ex.Message);
    }

    [Fact]
    public async Task GetVideoAsync_UpcomingBroadcast_CachedWithEmptyTtl()
    {
        var calls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            calls++;
            return StubYoutubeApiHttpFactory.JsonResponse("""
            {
              "items": [
                {
                  "id": "dQw4w9WgXcQ",
                  "snippet": { "title": "Premiere", "channelTitle": "Artist", "liveBroadcastContent": "upcoming" }
                }
              ]
            }
            """);
        });

        using var container = CreateContainer(
            ytService,
            dailyBudgetUnits: 500,
            cache: new YoutubeSearchCache(duration: TimeSpan.FromMinutes(30), emptyDuration: TimeSpan.Zero));
        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var first = await catalog.GetVideoAsync("dQw4w9WgXcQ", ct);
        var second = await catalog.GetVideoAsync("dQw4w9WgXcQ", ct);

        Assert.Equal("upcoming", first?.LiveBroadcastContent);
        Assert.Equal("upcoming", second?.LiveBroadcastContent);
        Assert.Equal(2, calls); // empty TTL (Zero) prevented 30-min caching
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_PaginatesUpToMaxItems()
    {
        var pageCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            Assert.EndsWith("/playlistItems", req.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            pageCalls++;
            var start = (pageCalls - 1) * 50 + 1;
            var items = string.Join(",", Enumerable.Range(start, 50).Select(i =>
                $$"""
                {
                  "snippet": {
                    "title": "Song {{i}}",
                    "channelTitle": "Playlist Owner",
                    "videoOwnerChannelId": "UC_ARTIST",
                    "videoOwnerChannelTitle": "Real Artist",
                    "resourceId": { "videoId": "vid{{i:00000000}}" }
                  }
                }
                """));
            var next = pageCalls < 4 ? $"\"nextPageToken\": \"P{pageCalls + 1}\"," : string.Empty;
            return StubYoutubeApiHttpFactory.JsonResponse($$"""{ {{next}} "items": [{{items}}] }""");
        });

        using var container = CreateContainer(
            ytService,
            dailyBudgetUnits: 500,
            limits: new AudioLimitsOptions { MaxPlaylistItems = 120 });
        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var tracks = await catalog.GetPlaylistTracksAsync("https://www.youtube.com/playlist?list=PL1234567890", ct);

        Assert.Equal(3, pageCalls);
        Assert.Equal(120, tracks.Count);
        Assert.Equal("Real Artist", tracks[0].ChannelTitle);
        Assert.Equal("UC_ARTIST", tracks[0].ChannelId);

        // Cached on repeat browse.
        var cached = await catalog.GetPlaylistTracksAsync("list=PL1234567890", ct);
        Assert.Equal(120, cached.Count);
        Assert.Equal(3, pageCalls);
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_SkipsPrivateDeletedAndInvalidIds_AndUsesVideoOwnerChannelTitle()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse("""
            {
              "items": [
                {
                  "snippet": {
                    "title": "Private video",
                    "channelTitle": "Curator",
                    "resourceId": { "videoId": "prv11111111" }
                  }
                },
                {
                  "snippet": {
                    "title": "Bad ID",
                    "channelTitle": "Curator",
                    "videoOwnerChannelId": "UC1",
                    "videoOwnerChannelTitle": "Artist",
                    "resourceId": { "videoId": "../escape" }
                  }
                },
                {
                  "snippet": {
                    "title": "Good Track",
                    "channelTitle": "Playlist Curator",
                    "videoOwnerChannelId": "UC_OWNER",
                    "videoOwnerChannelTitle": "Original Band",
                    "resourceId": { "videoId": "dQw4w9WgXcQ" },
                    "thumbnails": { "medium": { "url": "https://i.ytimg.com/vi/dQw4w9WgXcQ/mqdefault.jpg" } }
                  }
                }
              ]
            }
            """));

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();

        var tracks = await catalog.GetPlaylistTracksAsync(
            "https://www.youtube.com/playlist?list=PLvalid12345",
            TestContext.Current.CancellationToken);

        var track = Assert.Single(tracks);
        Assert.Equal("dQw4w9WgXcQ", track.Id);
        Assert.Equal("Original Band", track.ChannelTitle);
        Assert.Equal("UC_OWNER", track.ChannelId);
        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/mqdefault.jpg", track.ThumbnailUrl);
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_NotFound404_ThrowsUserFacing()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":404,"message":"Playlist not found.","errors":[{"reason":"playlistNotFound"}]}}""",
                HttpStatusCode.NotFound));

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.GetPlaylistTracksAsync("list=PLmissing123", TestContext.Current.CancellationToken));

        Assert.Contains("private or unavailable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_MixPlaylist_UsesYtDlpFallbackWithoutDataApi()
    {
        var apiCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            apiCalls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var ytDlp = Substitute.For<IYtDlpRunner>();
        ytDlp.RunAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Action<string>?>())
            .Returns(Task.FromResult(new YtDlpResult(
                0,
                """
                {
                  "entries": [
                    { "id": "dQw4w9WgXcQ", "title": "Mix Song 1", "channel": "Artist A", "thumbnails": [{ "url": "https://img.example/1.jpg" }] },
                    { "id": "bad-id!", "title": "Skip Me" },
                    { "id": "jNQXAC9IVRw", "title": "Mix Song 2", "uploader": "Uploader B" }
                  ]
                }
                """,
                string.Empty)));

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500, ytDlp: ytDlp);
        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var first = await catalog.GetPlaylistTracksAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=RDdQw4w9WgXcQ", ct);
        var second = await catalog.GetPlaylistTracksAsync("list=RDdQw4w9WgXcQ", ct);

        Assert.Equal(0, apiCalls);
        await ytDlp.Received(1).RunAsync(
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<Action<string>?>());
        Assert.Equal(2, first.Count);
        Assert.Equal("dQw4w9WgXcQ", first[0].Id);
        Assert.Equal("Artist A", first[0].ChannelTitle);
        Assert.Equal("Uploader B", first[1].ChannelTitle);
        Assert.Equal(2, second.Count);
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_OverlongFreeTextQuery_ThrowsBeforeHttp()
    {
        var httpCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            httpCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();
        var longQuery = new string('p', YoutubeApiOptions.MaxSearchQueryLength + 1);

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            catalog.GetPlaylistTracksAsync(longQuery, TestContext.Current.CancellationToken));

        Assert.Contains("too long", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_DeduplicatesVideoIdsAcrossPages()
    {
        var page = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            page++;
            return StubYoutubeApiHttpFactory.JsonResponse(page == 1
                ? """
                  {
                    "nextPageToken": "P2",
                    "items": [
                      { "snippet": { "title": "First", "videoOwnerChannelId": "UC1", "videoOwnerChannelTitle": "Artist", "resourceId": { "videoId": "dQw4w9WgXcQ" } } },
                      { "snippet": { "title": "Dup Same Page", "videoOwnerChannelId": "UC1", "videoOwnerChannelTitle": "Artist", "resourceId": { "videoId": "dQw4w9WgXcQ" } } }
                    ]
                  }
                  """
                : """
                  {
                    "items": [
                      { "snippet": { "title": "Dup Next Page", "videoOwnerChannelId": "UC1", "videoOwnerChannelTitle": "Artist", "resourceId": { "videoId": "dQw4w9WgXcQ" } } },
                      { "snippet": { "title": "Second", "videoOwnerChannelId": "UC2", "videoOwnerChannelTitle": "Band", "resourceId": { "videoId": "jNQXAC9IVRw" } } }
                    ]
                  }
                  """);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var catalog = container.Create<YoutubeCatalog>();

        var tracks = await catalog.GetPlaylistTracksAsync("list=PLdup1234567", TestContext.Current.CancellationToken);

        Assert.Equal(["dQw4w9WgXcQ", "jNQXAC9IVRw"], tracks.Select(t => t.Id));
    }

    [Fact]
    public async Task GetPlaylistTracksAsync_FreeText_ConsumesSearchBudgetOnce_AndCachesMiss()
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
        var catalog = container.Create<YoutubeCatalog>();
        var budget = container.Get<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<UserFacingException>(() => catalog.GetPlaylistTracksAsync("no-such-playlist-xyz", ct));
        await Assert.ThrowsAsync<UserFacingException>(() => catalog.GetPlaylistTracksAsync("no-such-playlist-xyz", ct));

        Assert.Equal(1, searchCalls);
        Assert.Equal(100, budget.UnitsUsedToday);
    }

    [Fact]
    public void MapMixPlaylistJson_MapsEntriesAndSkipsInvalidIds()
    {
        const string json = """
            {
              "entries": [
                {
                  "id": "dQw4w9WgXcQ",
                  "title": "Track One",
                  "thumbnails": [{ "url": "https://img.example/t1.jpg" }],
                  "channel": "Artist Channel",
                  "uploader": "Fallback Uploader"
                },
                {
                  "id": "not-valid!",
                  "title": "Corrupt Entry",
                  "channel": "Bad"
                },
                {
                  "id": "jNQXAC9IVRw",
                  "title": "Track Two",
                  "thumbnails": [{ "url": "https://img.example/t2.jpg" }],
                  "uploader": "Uploader Only"
                }
              ]
            }
            """;

        var tracks = YoutubeCatalog.MapMixPlaylistJson(json, maxItems: 10);

        Assert.NotNull(tracks);
        Assert.Equal(2, tracks.Count);
        Assert.Equal("dQw4w9WgXcQ", tracks[0].Id);
        Assert.Equal("Artist Channel", tracks[0].ChannelTitle);
        Assert.Equal("https://img.example/t1.jpg", tracks[0].ThumbnailUrl);
        Assert.Equal("jNQXAC9IVRw", tracks[1].Id);
        Assert.Equal("Uploader Only", tracks[1].ChannelTitle);

        Assert.Null(YoutubeCatalog.MapMixPlaylistJson("{not json", maxItems: 10));
        Assert.Null(YoutubeCatalog.MapMixPlaylistJson("""{"title":"Empty"}""", maxItems: 10));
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
        var catalog = container.Create<YoutubeCatalog>();
        var budget = container.Get<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var tracks = await catalog.GetChannelTracksAsync("UC_TEST_CHANNEL", maxResults: 10, ct);

        Assert.Equal(2, tracks.Count);
        Assert.Equal("musicTop333", tracks[0].Id);
        Assert.Equal("musicLow111", tracks[1].Id);
        Assert.DoesNotContain(requests, r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal));
        Assert.Equal(0, budget.UnitsUsedToday);

        var cached = await catalog.GetChannelTracksAsync("UC_TEST_CHANNEL", maxResults: 10, ct);
        Assert.Equal(2, cached.Count);
        Assert.Equal(2, requests.Count);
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
        using var container = await CreateAuthenticatedContainerAsync(youtube, TestContext.Current.CancellationToken);
        var page = await container.Create<YoutubeCatalog>()
            .GetLikedTracksAsync("google:u1", ct: TestContext.Current.CancellationToken);
        Assert.Equal("vid11111111", Assert.Single(page.Tracks).Id);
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
        using var container = await CreateAuthenticatedContainerAsync(youtube, TestContext.Current.CancellationToken);
        var page = await container.Create<YoutubeCatalog>()
            .GetLikedTracksAsync("google:u1", maxResults: 2, ct: TestContext.Current.CancellationToken);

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

        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        var catalog = container.Create<YoutubeCatalog>();

        var (tracks, nextPageToken) = await catalog.GetLikedTracksAsync(
            "google:u1",
            ct: TestContext.Current.CancellationToken);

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

        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        var catalog = container.Create<YoutubeCatalog>();

        var (tracks, nextPageToken) = await catalog.GetLikedTracksAsync(
            "google:u1",
            ct: TestContext.Current.CancellationToken);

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

        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        var catalog = container.Create<YoutubeCatalog>();

        var (tracks, nextPageToken) = await catalog.GetLikedTracksAsync(
            "google:u1",
            pageToken: "STUCK_TOKEN",
            ct: TestContext.Current.CancellationToken);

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
        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        await container.Create<YoutubeCatalog>()
            .GetLikedTracksAsync("google:u1", ct: TestContext.Current.CancellationToken);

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

        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        var catalog = container.Create<YoutubeCatalog>();

        _ = await catalog.GetLikedTracksAsync("google:u1", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(capturedUri);
        Assert.Contains("myRating=like", capturedUri!.Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("videoCategoryId", capturedUri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetLikedTracksAsync_Stale401_PreservesReconnectWithSameRefreshToken()
    {
        var ct = TestContext.Current.CancellationToken;
        IOAuthTokenStore? store = null;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(async (_, token) =>
        {
            await store!.StoreTokensAsync("google:u1", "replacement", null, TestClock.DefaultUtcNow.AddHours(1), cancellationToken: token);
            return StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":401,"message":"Invalid Credentials","errors":[{"reason":"authError"}]}}""",
                HttpStatusCode.Unauthorized);
        });
        using var container = await CreateAuthenticatedContainerAsync(ytService, ct);
        await container.SeedOAuthTokensAsync("google:u1", "old", "refresh", cancellationToken: ct);
        store = container.Get<IOAuthTokenStore>();

        var error = await Assert.ThrowsAsync<UserFacingException>(
            () => container.Create<YoutubeCatalog>().GetLikedTracksAsync("google:u1", ct: ct));
        Assert.Contains("try again", error.Message);

        var current = await store.GetTokensAsync("google:u1", ct);
        Assert.Equal("replacement", current?.AccessToken);
        Assert.Equal("refresh", current?.RefreshToken);
    }

    [Fact]
    public async Task GetLikedTracksAsync_401_ClearsTokensAndThrowsReauth()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":401,"message":"Invalid Credentials","errors":[{"reason":"authError"}]}}""",
                HttpStatusCode.Unauthorized));

        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        var catalog = container.Create<YoutubeCatalog>();
        var ct = TestContext.Current.CancellationToken;

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => catalog.GetLikedTracksAsync("google:u1", ct: ct));

        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonRevoked, ex.Reason);
        Assert.False(await container.Get<IOAuthTokenStore>().HasTokensAsync("google:u1", ct));
    }

    [Fact]
    public async Task GetLikedTracksAsync_403InsufficientPermissions_ThrowsReauthScope()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":403,"message":"Request had insufficient authentication scopes.","errors":[{"reason":"insufficientPermissions"}]}}""",
                HttpStatusCode.Forbidden));

        using var container = await CreateAuthenticatedContainerAsync(ytService, TestContext.Current.CancellationToken);
        var catalog = container.Create<YoutubeCatalog>();

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => catalog.GetLikedTracksAsync("google:u1", ct: TestContext.Current.CancellationToken));

        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonScope, ex.Reason);
        Assert.False(await container.Get<IOAuthTokenStore>().HasTokensAsync("google:u1", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("video", "dQw4w9WgXcQ", true)]
    [InlineData("video", "../bad", false)]
    [InlineData("search", "dQw4w9WgXcQ", true)]
    [InlineData("search", "short", false)]
    [InlineData("playlist", "dQw4w9WgXcQ", true)]
    [InlineData("playlist", "bad!", false)]
    public void ToTrack_MapsAllSourceTypes_AndRejectsInvalidIds(string kind, string videoId, bool expectedValid)
    {
        var thumbs = new ThumbnailDetails
        {
            Default__ = new Thumbnail { Url = "https://i.ytimg.com/vi/x/default.jpg" },
            Medium = new Thumbnail { Url = "https://i.ytimg.com/vi/x/mqdefault.jpg" },
            High = new Thumbnail { Url = "https://i.ytimg.com/vi/x/hqdefault.jpg" },
            Standard = new Thumbnail { Url = "https://i.ytimg.com/vi/x/sddefault.jpg" },
            Maxres = new Thumbnail { Url = "https://i.ytimg.com/vi/x/maxresdefault.jpg" }
        };

        var track = kind switch
        {
            "video" => YoutubeCatalog.ToTrack(new Video
            {
                Id = videoId,
                Snippet = new VideoSnippet
                {
                    Title = "Song",
                    ChannelId = "UC1",
                    ChannelTitle = "Artist",
                    CategoryId = "10",
                    LiveBroadcastContent = "none",
                    Thumbnails = thumbs
                },
                ContentDetails = new VideoContentDetails { Duration = "PT3M10S" },
                Statistics = new VideoStatistics { ViewCount = 42 }
            }),
            "search" => YoutubeCatalog.ToTrack(new SearchResult
            {
                Id = new ResourceId { VideoId = videoId },
                Snippet = new SearchResultSnippet
                {
                    Title = "Song",
                    ChannelId = "UC1",
                    ChannelTitle = "Artist",
                    LiveBroadcastContent = "none",
                    Thumbnails = thumbs
                }
            }),
            _ => YoutubeCatalog.ToTrack(new PlaylistItem
            {
                Snippet = new PlaylistItemSnippet
                {
                    Title = "Song",
                    ChannelTitle = "Playlist Owner",
                    VideoOwnerChannelId = "UC1",
                    VideoOwnerChannelTitle = "Artist",
                    ResourceId = new ResourceId { VideoId = videoId },
                    Thumbnails = thumbs
                }
            })
        };

        if (!expectedValid)
        {
            Assert.Null(track);
            return;
        }

        Assert.NotNull(track);
        Assert.Equal(videoId, track.Id);
        Assert.Equal("Song", track.Title);
        Assert.Equal("Artist", track.ChannelTitle);
        Assert.Equal("UC1", track.ChannelId);
        Assert.Equal("https://i.ytimg.com/vi/x/mqdefault.jpg", track.ThumbnailUrl);
        Assert.Equal("https://i.ytimg.com/vi/x/maxresdefault.jpg", track.LargeThumbnailUrl);
    }

    [Fact]
    public void ToTrack_NoMaxres_LargeFallsBackToStandardThenMedium()
    {
        var withStandard = YoutubeCatalog.ToTrack(new SearchResult
        {
            Id = new ResourceId { VideoId = "dQw4w9WgXcQ" },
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

        Assert.NotNull(withStandard);
        Assert.Equal("https://i.ytimg.com/vi/vid2/mqdefault.jpg", withStandard.ThumbnailUrl);
        Assert.Equal("https://i.ytimg.com/vi/vid2/sddefault.jpg", withStandard.LargeThumbnailUrl);

        var mediumOnly = YoutubeCatalog.ToTrack(new Video
        {
            Id = "jNQXAC9IVRw",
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

        Assert.NotNull(mediumOnly);
        Assert.Equal("https://i.ytimg.com/vi/vid3/mqdefault.jpg", mediumOnly.ThumbnailUrl);
        Assert.Equal("https://i.ytimg.com/vi/vid3/mqdefault.jpg", mediumOnly.LargeThumbnailUrl);
    }

    private static async Task<TestServiceContainer> CreateAuthenticatedContainerAsync(
        Google.Apis.YouTube.v3.YouTubeService ytService,
        CancellationToken ct)
    {
        var container = CreateContainer(ytService, dailyBudgetUnits: 100)
            .WithUser(FakeUserContext.Authenticated("google:u1"));
        await container.SeedOAuthTokensAsync(
            "google:u1",
            "tok",
            expiresAtUtc: container.Clock.GetUtcNow().AddHours(1),
            cancellationToken: ct);
        return container;
    }

    private static TestServiceContainer CreateContainer(
        Google.Apis.YouTube.v3.YouTubeService ytService,
        int dailyBudgetUnits,
        YoutubeSearchCache? cache = null,
        AudioLimitsOptions? limits = null,
        IYtDlpRunner? ytDlp = null)
    {
        var container = new TestServiceContainer()
            .WithConfig("YoutubeApiSettings:ApiKey", "test-api-key")
            .WithConfig("YoutubeApiSettings:DailySearchQuotaUnits", dailyBudgetUnits.ToString())
            .Replace(ytDlp ?? Substitute.For<IYtDlpRunner>())
            .Replace(ytService);

        if (limits is not null)
        {
            container.Replace(limits);
        }

        if (cache is not null)
        {
            container.Replace(cache);
        }

        return container;
    }
}
