using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Persistence)]
public class SqliteUserStoreTests
{
    [Fact]
    public async Task UpsertAndGet_PersistsProfileAndUpdatesLastSeen()
    {
        var t0 = new DateTimeOffset(2030, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = TestOptions.Clock(t0);
        using var db = new SqliteTestDatabase("users.db");
        var store = db.CreateUserStore(clock);
        var ct = TestContext.Current.CancellationToken;

        Assert.Null(await store.GetAsync("google:missing", ct));

        await store.UpsertAsync("google:alice", "alice@example.com", "Alice", "https://img/a.png", ct);
        var first = await store.GetAsync("google:alice", ct);

        Assert.NotNull(first);
        Assert.Equal("google:alice", first.UserId);
        Assert.Equal("alice@example.com", first.Email);
        Assert.Equal("Alice", first.DisplayName);
        Assert.Equal("https://img/a.png", first.AvatarUrl);
        Assert.Equal(t0, first.CreatedAtUtc);
        Assert.Equal(t0, first.LastSeenAtUtc);

        clock.Advance(TimeSpan.FromHours(2));
        await store.UpsertAsync("google:alice", null, "Alice Updated", null, ct);
        var second = await store.GetAsync("google:alice", ct);

        Assert.NotNull(second);
        Assert.Equal("alice@example.com", second.Email);
        Assert.Equal("Alice Updated", second.DisplayName);
        Assert.Equal("https://img/a.png", second.AvatarUrl);
        Assert.Equal(t0, second.CreatedAtUtc);
        Assert.Equal(t0.AddHours(2), second.LastSeenAtUtc);
    }
}
