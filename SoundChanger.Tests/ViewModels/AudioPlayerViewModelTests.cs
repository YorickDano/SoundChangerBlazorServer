using Microsoft.JSInterop;
using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class AudioPlayerViewModelTests
{
    [Fact]
    public async Task DownloadAsync_RateLimitsProcessActionWhenWavRequiresConversion()
    {
        using var temp = new TempDirectory();
        var wav1 = AudioTestData.CreateWave(temp.Path, "one.wav", seconds: 0.5);
        var wav2 = AudioTestData.CreateWave(temp.Path, "two.wav", seconds: 0.5);
        using var workspace = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.Path, new NullYoutubeDownloader());
        var service = workspace.AudioService;
        service.AddAudio(AudioFile.Init(wav1, temp.Path));
        var firstId = service.GetCurrentFile().Id;
        service.AddAudio(AudioFile.Init(wav2, temp.Path));
        var secondId = service.GetCurrentFile().Id;

        using var limiter = TestRateLimiters.WithOptions(new RateLimitOptions
        {
            Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 }
        });
        var userContext = FakeUserContext.Guest(workspace.WorkspaceKey);
        var js = new FakeJsRuntime();
        var vm = new AudioPlayerViewModel(service, js, limiter, userContext);

        // Exhaust the single Process permit before trying to convert the WAV.
        limiter.EnsureAllowed(RateLimitedAction.Process, userContext.Current);

        Assert.True(service.NeedsMp3Conversion(firstId));
        Assert.True(service.NeedsMp3Conversion(secondId));

        await vm.DownloadAsync(secondId);

        Assert.NotNull(vm.ErrorMessage);
        Assert.StartsWith("Too many requests", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, js.DownloadCalls);
        Assert.False(vm.IsDownloading);
    }

    [Fact]
    public async Task DownloadAsync_SkipsProcessRateLimitWhenFileIsAlreadyMp3()
    {
        using var temp = new TempDirectory();
        var mp3Path = temp.File("ready.mp3");
        File.WriteAllBytes(mp3Path, [0x49, 0x44, 0x33, 0x00]);
        using var workspace = new UserWorkspace(WorkspaceKey.CreateGuest(), temp.Path, new NullYoutubeDownloader());
        var service = workspace.AudioService;
        service.AddAudio(AudioFile.Init(mp3Path, temp.Path));

        using var limiter = TestRateLimiters.WithOptions(new RateLimitOptions
        {
            Process = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 }
        });
        var userContext = FakeUserContext.Guest(workspace.WorkspaceKey);
        // Exhaust Process budget completely.
        limiter.EnsureAllowed(RateLimitedAction.Process, userContext.Current);

        var js = new FakeJsRuntime();
        var vm = new AudioPlayerViewModel(service, js, limiter, userContext);

        Assert.False(service.NeedsMp3Conversion());

        await vm.DownloadAsync();

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(1, js.DownloadCalls);
    }

    private sealed class FakeJsRuntime : IJSRuntime
    {
        public int DownloadCalls { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            if (identifier == "downloadFileFromFile")
            {
                DownloadCalls++;
            }

            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
