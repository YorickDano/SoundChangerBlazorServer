using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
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

    private static TestServiceContainer CreateContainer(
        Google.Apis.YouTube.v3.YouTubeService ytService,
        int dailyBudgetUnits) =>
        new TestServiceContainer().ConfigureServices(services =>
        {
            services.AddSingleton(Options.Create(new YoutubeApiOptions
            {
                ApiKey = "test-api-key",
                DailySearchQuotaUnits = dailyBudgetUnits
            }));
            services.AddSingleton(ytService);
            services.AddSingleton<YoutubeSearchCache>();
            services.AddSingleton<YoutubeQuotaBudget>();
            services.AddScoped<YoutubeMusicService>();
        });
}
