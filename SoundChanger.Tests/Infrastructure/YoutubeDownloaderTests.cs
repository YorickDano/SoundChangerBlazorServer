using System.Net;
using System.Text;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeDownloaderTests
{
    [Fact]
    public async Task SearchVideosAsync_DirectVideoUrlUsesVideosListWithoutConsumingSearchBudget()
    {
        var requests = new List<Uri>();
        var handler = new StubHttpMessageHandler(req =>
        {
            requests.Add(req.RequestUri!);
            if (req.RequestUri!.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "items": [
                    { "id": "dQw4w9WgXcQ", "snippet": { "title": "Direct Hit", "channelTitle": "Channel" } }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var ytService = CreateYouTubeService(handler);
        using var cache = new YoutubeSearchCache();
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 100, TestClock.Create());
        var downloader = CreateDownloader(ytService, cache, budget);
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
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
            {
                searchCalls++;
                return JsonResponse("""{ "items": [] }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var ytService = CreateYouTubeService(handler);
        using var cache = new YoutubeSearchCache();
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 500, TestClock.Create());
        var downloader = CreateDownloader(ytService, cache, budget);
        var ct = TestContext.Current.CancellationToken;

        var first = await downloader.SearchVideosAsync("nothing-matches-here", ct);
        var second = await downloader.SearchVideosAsync("nothing-matches-here", ct);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(1, searchCalls);
        Assert.Equal(100, budget.UnitsUsedToday);
    }

    private static YoutubeDownloader CreateDownloader(
        YouTubeService ytService,
        YoutubeSearchCache cache,
        YoutubeQuotaBudget budget) =>
        new(
            Options.Create(new YoutubeApiOptions { ApiKey = "test-api-key" }),
            Options.Create(new YoutubeDownloaderOptions
            {
                BaseVideoUrl = SoundChanger.Core.Utils.YoutubeIds.DefaultVideoBaseUrl,
                BasePlaylistUrl = SoundChanger.Core.Utils.YoutubeIds.DefaultPlaylistBaseUrl
            }),
            ytService,
            cache,
            limits: new AudioLimitsOptions(),
            quotaBudget: budget);

    private static YouTubeService CreateYouTubeService(HttpMessageHandler handler) =>
        new(new BaseClientService.Initializer
        {
            ApiKey = "test-api-key",
            ApplicationName = "SoundChanger.Tests",
            HttpClientFactory = new SingleHandlerHttpClientFactory(handler)
        });

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : Google.Apis.Http.IHttpClientFactory
    {
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args) =>
            new(new ConfigurableMessageHandler(handler));
    }
}
