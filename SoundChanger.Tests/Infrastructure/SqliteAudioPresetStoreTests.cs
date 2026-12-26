using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Persistence)]
public class SqliteAudioPresetStoreTests
{
    [Fact]
    public async Task SaveAndList_ReturnsNewestFirstAndOverwritesCaseInsensitively()
    {
        using var db = new TestSqliteDatabase("presets.db");
        var clock = TestClock.Create();
        var store = db.CreateAudioPresetStore(clock);
        var ct = TestContext.Current.CancellationToken;

        var first = await store.SaveAsync(
            "google:u1",
            "Warm Bass",
            AudioEffectsSettings.Create(tempo: 0.95, pitch: 1.0, bassGainDb: 4.5),
            ct);

        clock.Advance(TimeSpan.FromSeconds(10));
        var second = await store.SaveAsync(
            "google:u1",
            "Night Run",
            AudioEffectsSettings.Create(tempo: 1.3, pitch: 1.1892),
            ct);

        var list = await store.ListAsync("google:u1", ct);
        Assert.Equal(2, list.Count);
        Assert.Equal(second.Id, list[0].Id);
        Assert.Equal(first.Id, list[1].Id);
        Assert.Equal(1.1892, list[0].Pitch);

        clock.Advance(TimeSpan.FromSeconds(10));
        var updated = await store.SaveAsync(
            "google:u1",
            "  warm   bass ",
            AudioEffectsSettings.Create(tempo: 0.9, pitch: 0.9439, bassGainDb: 7.0),
            ct);

        Assert.Equal(first.Id, updated.Id);
        Assert.Equal("warm bass", updated.Name);

        var afterUpdate = await store.ListAsync("google:u1", ct);
        Assert.Equal(2, afterUpdate.Count);
        Assert.Equal(first.Id, afterUpdate[0].Id);
        Assert.Equal(7.0, afterUpdate[0].BassGainDb);
        Assert.Equal(0.9439, afterUpdate[0].Pitch);
    }

    [Fact]
    public async Task Presets_AreStrictlyIsolatedPerUser()
    {
        using var db = new TestSqliteDatabase("presets-isolation.db");
        var store = db.CreateAudioPresetStore();
        var ct = TestContext.Current.CancellationToken;

        var alicePreset = await store.SaveAsync("google:alice", "Alice Mix", AudioEffectsSettings.Create(tempo: 1.1), ct);
        await store.SaveAsync("google:bob", "Bob Mix", AudioEffectsSettings.Create(tempo: 0.9), ct);

        Assert.Single(await store.ListAsync("google:alice", ct));
        Assert.Single(await store.ListAsync("google:bob", ct));

        Assert.False(await store.DeleteAsync("google:bob", alicePreset.Id, ct));
        Assert.Single(await store.ListAsync("google:alice", ct));

        Assert.True(await store.DeleteAsync("google:alice", alicePreset.Id, ct));
        Assert.Empty(await store.ListAsync("google:alice", ct));
        Assert.Single(await store.ListAsync("google:bob", ct));
    }

    [Fact]
    public async Task Save_EnforcesMaxUserPresets_WhileAllowingOverwrite()
    {
        using var db = new TestSqliteDatabase("presets-cap.db");
        var store = db.CreateAudioPresetStore();
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < AudioPreset.MaxUserPresets; i++)
        {
            await store.SaveAsync("google:u1", $"Preset {i + 1}", AudioEffectsSettings.Create(tempo: 1.0 + i * 0.01), ct);
        }

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            store.SaveAsync("google:u1", "One Too Many", AudioEffectsSettings.Default, ct));
        Assert.Contains(AudioPreset.MaxUserPresets.ToString(), ex.Message, StringComparison.Ordinal);

        // Overwriting an existing preset by name still succeeds at the cap.
        var overwritten = await store.SaveAsync("google:u1", "preset 1", AudioEffectsSettings.Create(bassGainDb: 5.0), ct);
        Assert.Equal(5.0, overwritten.BassGainDb);
        Assert.Equal(AudioPreset.MaxUserPresets, (await store.ListAsync("google:u1", ct)).Count);
    }
}
