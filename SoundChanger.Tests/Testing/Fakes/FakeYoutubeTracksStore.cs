using System.Collections.Concurrent;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeYoutubeTracksStore : IYoutubeTracksStore
{
    private readonly ConcurrentDictionary<string, SavedYoutubeTracks> _byUser = new(StringComparer.Ordinal);
    private int _saveCalls;

    public int SaveCalls => Volatile.Read(ref _saveCalls);

    public FakeYoutubeTracksStore Seed(string userId, SavedYoutubeTracks tracks)
    {
        _byUser[userId] = tracks;
        return this;
    }

    public SavedYoutubeTracks Get(string userId) =>
        _byUser.TryGetValue(userId, out var stored) ? stored : new SavedYoutubeTracks();

    public Task<SavedYoutubeTracks> LoadAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Get(userId));

    public Task SaveAsync(string userId, SavedYoutubeTracks tracks, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _saveCalls);
        _byUser[userId] = tracks;
        return Task.CompletedTask;
    }

    public Task ClearAsync(string userId, CancellationToken cancellationToken = default)
    {
        _byUser.TryRemove(userId, out _);
        return Task.CompletedTask;
    }
}
