using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeDownloaderTests
{
    [Fact]
    public async Task SearchVideosAsync_DirectVideoUrlUsesVideosListWithoutConsumingSearchBudget()
    {
        var requests = new List<Uri>();
        using var ytService = StubYoutubeApiHttpFactory.CreateService(req =>
        {
            requests.Add(req.RequestUri!);
            return req.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal)
                ? StubYoutubeApiHttpFactory.JsonResponse("""
                {
                  "items": [
                    { "id": "dQw4w9WgXcQ", "snippet": { "title": "Direct Hit", "channelTitle": "Channel" } }
                  ]
                }
                """)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 100);
        var downloader = container.GetRequiredService<YoutubeDownloader>();
        var budget = container.GetRequiredService<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var first = await downloader.SearchVideosAsync("youtu.be/dQw4w9WgXcQ?t=10", ct);
        var second = await downloader.GetVideoAsync("dQw4w9WgXcQ", ct);

        var video = Assert.Single(first);
        Assert.Equal("dQw4w9WgXcQ", video.Id);
        Assert.Equal("Direct Hit", video.Title);
        Assert.NotNull(second);
        Assert.Equal("Direct Hit", second.Title);
        Assert.Single(requests); // second call hit cache
        Assert.DoesNotContain(requests, r => r.AbsolutePath.EndsWith("/search", StringComparison.Ordinal));
        Assert.Equal(0, budget.UnitsUsedToday);
    }

    [Fact]
    public async Task SearchVideosAsync_FreeTextConsumesSearchBudgetAndCachesEmptyResults()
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
        var downloader = container.GetRequiredService<YoutubeDownloader>();
        var budget = container.GetRequiredService<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        var first = await downloader.SearchVideosAsync("nothing-matches-here", ct);
        var second = await downloader.SearchVideosAsync("nothing-matches-here", ct);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(1, searchCalls);
        Assert.Equal(100, budget.UnitsUsedToday);
    }

    [Fact]
    public async Task GetPlaylistAsync_CachesEmptyPlaylistSearchMisses()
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
        var downloader = container.GetRequiredService<YoutubeDownloader>();
        var budget = container.GetRequiredService<YoutubeQuotaBudget>();
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<UserFacingException>(() => downloader.GetPlaylistAsync("no-such-playlist-xyz", ct));
        await Assert.ThrowsAsync<UserFacingException>(() => downloader.GetPlaylistAsync("no-such-playlist-xyz", ct));

        Assert.Equal(1, searchCalls);
        Assert.Equal(100, budget.UnitsUsedToday);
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
            services.AddSingleton(Options.Create(new YoutubeDownloaderOptions
            {
                BaseVideoUrl = YoutubeIds.DefaultVideoBaseUrl,
                BasePlaylistUrl = YoutubeIds.DefaultPlaylistBaseUrl
            }));
            services.AddSingleton(ytService);
            services.AddSingleton<YoutubeSearchCache>();
            services.AddSingleton<YoutubeQuotaBudget>();
            services.AddSingleton<YoutubeDownloader>();
        });
}
