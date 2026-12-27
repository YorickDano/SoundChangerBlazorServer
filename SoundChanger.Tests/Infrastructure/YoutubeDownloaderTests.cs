using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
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
    public async Task SearchVideosAsync_Quota403_ThrowsUserFacing()
    {
        var httpCalls = 0;
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
        {
            httpCalls++;
            return StubYoutubeApiHttpFactory.JsonResponse(
                """{"error":{"code":403,"message":"Quota exceeded.","errors":[{"reason":"quotaExceeded"}]}}""",
                HttpStatusCode.Forbidden);
        });

        using var container = CreateContainer(ytService, dailyBudgetUnits: 500);
        var downloader = container.GetRequiredService<YoutubeDownloader>();
        var ct = TestContext.Current.CancellationToken;

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            downloader.SearchVideosAsync("synthwave", ct));

        Assert.Contains("daily quota", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, httpCalls);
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

    [Fact]
    public void TryGetPrintedFilePath_RejectsPathOutsideWorkDir()
    {
        using var dir = new TestDirectory();
        var workDir = dir.SubDirectory("work");
        var outsideFile = dir.WriteBytes("x.mp3", [1, 2, 3]);
        var insideFile = dir.WriteBytes(Path.Combine("work", "dQw4w9WgXcQ.mp3"), [1, 2, 3]);

        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath("../x.mp3\n", workDir));
        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath(outsideFile + "\n", workDir));
        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath(Path.Combine(workDir, "missing.mp3"), workDir));
        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath(string.Empty, workDir));

        var accepted = YoutubeDownloader.TryGetPrintedFilePath("warning line\n" + insideFile + "\n", workDir);
        Assert.Equal(Path.GetFullPath(insideFile), accepted);

        var acceptedRelative = YoutubeDownloader.TryGetPrintedFilePath("dQw4w9WgXcQ.mp3\n", workDir);
        Assert.Equal(Path.GetFullPath(insideFile), acceptedRelative);
    }

    [Fact]
    public void MapPlaylistJson_MapsEntriesAndSkipsInvalidIds()
    {
        const string json = """
            {
              "title": "Synthwave Mix",
              "thumbnails": [
                { "url": "https://img.example/pl-1.jpg" },
                { "url": "https://img.example/pl-2.jpg" }
              ],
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

        var playlist = YoutubeDownloader.MapPlaylistJson("PL9876543210", json, maxItems: 10);

        Assert.NotNull(playlist);
        Assert.Equal("PL9876543210", playlist.Id);
        Assert.Equal("Synthwave Mix", playlist.Title);
        Assert.Equal("https://www.youtube.com/playlist?list=PL9876543210", playlist.Url);
        Assert.Equal("https://img.example/pl-1.jpg", playlist.ThumbnailUrl);
        Assert.Equal(2, playlist.Videos.Count);

        Assert.Equal("dQw4w9WgXcQ", playlist.Videos[0].Id);
        Assert.Equal("Track One", playlist.Videos[0].Title);
        Assert.Equal("https://img.example/t1.jpg", playlist.Videos[0].ThumbnailUrl);
        Assert.Equal("Artist Channel", playlist.Videos[0].ChannelTitle);

        Assert.Equal("jNQXAC9IVRw", playlist.Videos[1].Id);
        Assert.Equal("Track Two", playlist.Videos[1].Title);
        Assert.Equal("https://img.example/t2.jpg", playlist.Videos[1].ThumbnailUrl);
        Assert.Equal("Uploader Only", playlist.Videos[1].ChannelTitle);

        Assert.Null(YoutubeDownloader.MapPlaylistJson("PL9876543210", "{not json", maxItems: 10));
        Assert.Null(YoutubeDownloader.MapPlaylistJson("PL9876543210", """{"title":"Empty"}""", maxItems: 10));
    }

    [Fact]
    public async Task DownloadAudioAsync_RequiresExistingOutputDirectory()
    {
        using var ytService = StubYoutubeApiHttpFactory.CreateService(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound));
        using var container = CreateContainer(ytService, dailyBudgetUnits: 100);
        var downloader = container.GetRequiredService<YoutubeDownloader>();
        using var dir = new TestDirectory();
        var missingDir = Path.Combine(dir.RootPath, "does-not-exist");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAudioAsync("dQw4w9WgXcQ", missingDir, TestContext.Current.CancellationToken));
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
            services.AddSingleton(new ExternalToolsOptions());
            services.AddSingleton<AudioJobScheduler>();
            services.AddSingleton(ytService);
            services.AddSingleton<YoutubeSearchCache>();
            services.AddSingleton<YoutubeQuotaBudget>();
            services.AddSingleton<YoutubeDownloader>();
        });
}
