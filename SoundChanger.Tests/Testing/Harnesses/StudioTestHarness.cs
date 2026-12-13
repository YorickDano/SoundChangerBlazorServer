using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class StudioTestHarness(
    AudioLimitsOptions? limits = null,
    FakeYoutubeDownloader? downloader = null)
    : TestServiceContainer(audioLimits: limits, downloader: downloader)
{
    private StudioViewModel? _viewModel;

    public StudioViewModel ViewModel => _viewModel ??= GetRequiredService<StudioViewModel>();

    public AudioUploadService UploadService => GetRequiredService<AudioUploadService>();

    public StudioTestHarness WithDownloader(Action<FakeYoutubeDownloader> configure)
    {
        configure(Downloader);
        return this;
    }
}
