using System.Net;
using Google.Apis.Auth.OAuth2.Flows;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChanger.Tests.Testing.Http;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class YoutubeConnectionServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_DelayedLikesCannotRestoreTracksOrCursor(bool loadMore)
    {
        const string userId = "google:alice";
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("oauth-disconnect-race.db");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? loading = null;

        using var flow = StubGoogleAuthFlowFactory.Create(async (_, _) =>
        {
            response.SetResult();
            await loading!;
            return HttpTestResponses.Status(HttpStatusCode.OK);
        });

        using var container = CreateSqliteContainer(db, flow, userId);
        var tokens = container.GetRequiredService<IOAuthTokenStore>();
        var tracks = container.GetRequiredService<IYoutubeTracksStore>();
        await tokens.StoreTokensAsync(userId, "access", "refresh", container.Clock.GetUtcNow().AddHours(1), null, ct);

        var vm = container.GetRequiredService<YoutubeMusicViewModel>();
        if (loadMore)
        {
            container.YoutubeMusicService.LikedPages[""] = ([TestYoutubeData.Track("first")], "page-2");
            await vm.InitializeAsync();
            Assert.Single((await tracks.LoadAsync(userId, ct)).Tracks);
        }

        container.YoutubeMusicService.OnGetLikedTracks = async (_, _, token) =>
        {
            started.SetResult();
            await response.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return ([TestYoutubeData.Track("late")], "stale-cursor");
        };
        loading = loadMore ? vm.LoadMoreLikedAsync() : vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Complete the other tab's request after local cleanup but before Google responds to revocation.
        var service = container.GetRequiredService<YoutubeConnectionService>();
        await service.DisconnectAsync(userId, ct);
        await loading.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var saved = await tracks.LoadAsync(userId, ct);
        Assert.Empty(saved.Tracks);
        Assert.Null(saved.NextPageToken);
        Assert.True(vm.NeedsYoutubeConnection);
        Assert.Empty(vm.Shelves);
        Assert.Null(vm.HeroTrack);
        Assert.False(await tokens.HasTokensAsync(userId, ct));
    }

    [Fact]
    public async Task DisconnectAsync_ClearsLocalTokensEvenWhenRevokeIsCancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("oauth-disconnect-cancel.db");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);

        using var flow = StubGoogleAuthFlowFactory.Create((_, token) =>
        {
            request.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        });

        using var container = CreateSqliteContainer(db, flow);
        var tokens = container.GetRequiredService<IOAuthTokenStore>();
        var tracks = container.GetRequiredService<IYoutubeTracksStore>();
        await tokens.StoreTokensAsync("google:alice", "access", "refresh", container.Clock.GetUtcNow(), null, ct);
        await tracks.SaveAsync("google:alice",
            TestYoutubeData.Cached(tracks: TestYoutubeData.Track("a1", "Alice Song")), ct);

        var service = container.GetRequiredService<YoutubeConnectionService>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DisconnectAsync("google:alice", request.Token));
        Assert.False(await tokens.HasTokensAsync("google:alice", ct));
        Assert.Empty((await tracks.LoadAsync("google:alice", ct)).Tracks);
    }

    [Fact]
    public async Task DisconnectAsync_RevokesAndClearsOnlyCallerTokensAndTracks_EvenIfRevokeFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("oauth-disconnect-isolation.db");
        var revokeCalls = 0;
        string? revokedUrl = null;
        string? revokedBody = null;
        using var flow = StubGoogleAuthFlowFactory.Create(async (req, token) =>
        {
            Interlocked.Increment(ref revokeCalls);
            revokedUrl = req.RequestUri?.ToString();
            revokedBody = req.Content is null ? null : await req.Content.ReadAsStringAsync(token);
            throw new HttpRequestException("Upstream Google 500");
        });

        using var container = CreateSqliteContainer(db, flow);
        var tokens = container.GetRequiredService<IOAuthTokenStore>();
        var tracks = container.GetRequiredService<IYoutubeTracksStore>();

        var expiry = container.Clock.GetUtcNow().AddHours(1);
        await tokens.StoreTokensAsync("google:alice", "access-a", "refresh-a", expiry, null, ct);
        await tokens.StoreTokensAsync("google:bob", "access-b", "refresh-b", expiry, null, ct);

        await tracks.SaveAsync("google:alice", TestYoutubeData.Cached(tracks: TestYoutubeData.Track("a1", "Alice Song")), ct);
        await tracks.SaveAsync("google:bob", TestYoutubeData.Cached(tracks: TestYoutubeData.Track("b1", "Bob Song")), ct);

        var service = container.GetRequiredService<YoutubeConnectionService>();
        await service.DisconnectAsync("google:alice", ct);

        Assert.Equal(1, revokeCalls);
        Assert.True(
            (revokedUrl?.Contains("refresh-a", StringComparison.Ordinal) == true)
            || (revokedBody?.Contains("refresh-a", StringComparison.Ordinal) == true),
            $"Expected revoke request to include refresh-a, got url='{revokedUrl}' body='{revokedBody}'.");

        Assert.Null(await tokens.GetTokensAsync("google:alice", ct));
        var bobTokens = await tokens.GetTokensAsync("google:bob", ct);
        Assert.NotNull(bobTokens);
        Assert.Equal("access-b", bobTokens.AccessToken);

        Assert.Empty((await tracks.LoadAsync("google:alice", ct)).Tracks);
        Assert.Single((await tracks.LoadAsync("google:bob", ct)).Tracks);
    }

    private static TestServiceContainer CreateSqliteContainer(
        TestSqliteDatabase db,
        IAuthorizationCodeFlow flow,
        string? authenticatedUserId = null)
    {
        var container = new TestServiceContainer();
        if (!string.IsNullOrWhiteSpace(authenticatedUserId))
        {
            container.WithUser(FakeUserContext.Authenticated(authenticatedUserId));
        }

        container.Replace<IOAuthTokenStore>(db.CreateOAuthTokenStore(container.DataProtection, container.Clock));
        container.Replace<IYoutubeTracksStore>(db.CreateYoutubeTracksStore(container.Clock));
        container.Replace(flow);
        return container;
    }
}
