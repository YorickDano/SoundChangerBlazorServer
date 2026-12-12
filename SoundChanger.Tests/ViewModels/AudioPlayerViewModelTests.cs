using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class AudioPlayerViewModelTests
{
    [Fact]
    public async Task DownloadAsync_RateLimitsProcessActionWhenWavRequiresConversion()
    {
        using var harness = new AudioPlayerTestHarness()
            .WithRateLimit(o => o.Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        var first = harness.Workspace.AddWaveTrack("one.wav", seconds: 0.5);
        var second = harness.Workspace.AddWaveTrack("two.wav", seconds: 0.5);
        harness.ExhaustRateLimit(RateLimitedAction.Process);

        Assert.True(harness.Workspace.AudioService.NeedsMp3Conversion(first.Id));
        Assert.True(harness.Workspace.AudioService.NeedsMp3Conversion(second.Id));

        await harness.ViewModel.DownloadAsync(second.Id);

        Assert.NotNull(harness.ViewModel.ErrorMessage);
        Assert.StartsWith("Too many requests", harness.ViewModel.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, harness.JsRuntime.DownloadCalls);
        Assert.False(harness.ViewModel.IsDownloading);
    }

    [Fact]
    public async Task DownloadAsync_SkipsProcessRateLimitWhenFileIsAlreadyMp3()
    {
        using var harness = new AudioPlayerTestHarness()
            .WithRateLimit(o => o.Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.Workspace.AddMp3StubTrack("ready.mp3");
        harness.ExhaustRateLimit(RateLimitedAction.Process);

        Assert.False(harness.Workspace.AudioService.NeedsMp3Conversion());

        await harness.ViewModel.DownloadAsync();

        Assert.Null(harness.ViewModel.ErrorMessage);
        Assert.Equal(1, harness.JsRuntime.DownloadCalls);
    }
}
