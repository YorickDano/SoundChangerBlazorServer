using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Infrastructure;

public class SqliteUserStoreTests
{
    [Fact]
    public async Task UpsertAndGet_PersistsProfileAndUpdatesLastSeen()
    {
        using var temp = new TempDirectory();
        var t0 = new DateTimeOffset(2030, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        using var db = new SqliteDatabase(temp.File("users.db"));
        var store = new SqliteUserStore(db, clock);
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
