using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class PlayerDockStateTests
{
    [Fact]
    public void VisibilityAndDismissal_StayPersistentOffStudioAndRestoreOnStudio()
    {
        using var ws = new TestWorkspace();
        var track = ws.AddWaveTrack("song.wav", seconds: 1.0);
        var state = new PlayerDockState();
        var notifications = 0;
        state.Changed += () => notifications++;

        Assert.False(state.IsVisible());

        var settings = AudioEffectsSettings.Default with { Tempo = 1.25 };
        state.SyncFromStudio(track, settings, livePreviewEnabled: true, isBusy: false, isDownloading: false);

        Assert.True(state.IsVisible());
        state.UpdateRoute("youtubemusic");
        Assert.True(state.IsVisible());
        Assert.True(state.LivePreviewEnabled);
        Assert.Equal(1.25, state.LiveSettings.Tempo);

        // User closes dock on YouTube Music / Cutter -> hidden off-Studio, restores on returning to Studio.
        state.DismissOffStudio();
        Assert.False(state.IsVisible());

        state.UpdateRoute("");
        Assert.False(state.IsHiddenOffStudio);
        Assert.True(state.IsVisible());

        // Deleting the active track from library clears the dock.
        ws.AudioService.DeleteTrack(track.Id);
        state.SyncWithLibrary(ws.AudioService);
        Assert.Null(state.Track);
        Assert.False(state.IsVisible());
        Assert.True(notifications >= 4);
    }

    [Fact]
    public void UpdateRoute_TracksStudioAndCutterFlagsAndRestoresOnStudio()
    {
        using var ws = new TestWorkspace();
        var track = ws.AddWaveTrack("song.wav", seconds: 0.6);
        var state = new PlayerDockState();
        state.SyncFromStudio(track, AudioEffectsSettings.Default, livePreviewEnabled: false, isBusy: false, isDownloading: false);

        state.UpdateRoute("youtubemusic?auth=ok");
        Assert.False(state.IsOnStudio);
        Assert.False(state.IsOnCutter);

        state.DismissOffStudio();
        Assert.False(state.IsVisible());

        state.UpdateRoute("cutter?trackId=1");
        Assert.False(state.IsOnStudio);
        Assert.True(state.IsOnCutter);
        Assert.False(state.IsVisible());

        state.UpdateRoute("?trackId=1");
        Assert.True(state.IsOnStudio);
        Assert.False(state.IsOnCutter);
        Assert.True(state.IsVisible());
    }

    [Fact]
    public async Task RequestDownloadAsync_ReturnsImmediateMp3AndRateLimitsWavConversion()
    {
        using var harness = new SoundChanger.Tests.Testing.Harnesses.TestServiceContainer()
            .WithRateLimit(o => o.Process = new SoundChangerBlazorServer.Security.RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        var mp3 = harness.Workspace.AddMp3StubTrack("ready.mp3");
        var wav = harness.Workspace.AddWaveTrack("need-mp3.wav", seconds: 0.5);
        harness.ExhaustRateLimit(SoundChangerBlazorServer.Security.RateLimitedAction.Process);

        var dock = harness.GetRequiredService<PlayerDockState>();

        // Already MP3 -> returns immediately without hitting Process rate limit.
        var immediate = await dock.RequestDownloadAsync(harness.Workspace.UserWorkspace, mp3.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(immediate);
        Assert.Equal(mp3.Id, immediate.Id);
        Assert.Null(dock.ErrorMessage);

        var version = await harness.Workspace.AudioService.ApplyEffectsAsync(wav.Id,
            new AudioEffectsSettings { OutputFormat = AudioOutputFormat.Wav }, TestContext.Current.CancellationToken);
        var ready = await dock.RequestDownloadAsync(harness.Workspace.UserWorkspace, version.Id, TestContext.Current.CancellationToken);
        Assert.Equal(version, ready);
        Assert.Null(dock.LastSubmittedDownloadJob);

        // Original WAV needs conversion -> hits Process rate limit and sets ErrorMessage.
        var queued = await dock.RequestDownloadAsync(harness.Workspace.UserWorkspace, wav.Id, TestContext.Current.CancellationToken);
        Assert.Null(queued);
        Assert.NotNull(dock.ErrorMessage);
        Assert.StartsWith("Too many requests", dock.ErrorMessage, StringComparison.Ordinal);
    }
}
