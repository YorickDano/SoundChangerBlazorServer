using System.Net;
using Google.Apis.Auth.OAuth2.Flows;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChanger.Tests.Testing.Http;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class YoutubeConnectionServiceTests
{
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
        await tokens.StoreTokensAsync("google:alice", "access", "refresh", container.Clock.GetUtcNow(), null, ct);

        var service = container.GetRequiredService<YoutubeConnectionService>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DisconnectAsync("google:alice", request.Token));
        Assert.False(await tokens.HasTokensAsync("google:alice", ct));
    }

    [Fact]
    public async Task DisconnectAsync_RevokesAndClearsOnlyCallerTokens_EvenIfRevokeFails()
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

        var expiry = container.Clock.GetUtcNow().AddHours(1);
        await tokens.StoreTokensAsync("google:alice", "access-a", "refresh-a", expiry, null, ct);
        await tokens.StoreTokensAsync("google:bob", "access-b", "refresh-b", expiry, null, ct);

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
        container.Replace(flow);
        return container;
    }
}
