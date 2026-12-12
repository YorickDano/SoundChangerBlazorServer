using SoundChanger.Core.Options;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class AudioPlayerTestHarness(AudioLimitsOptions? limits = null)
    : TestServiceContainer(audioLimits: limits)
{
    private AudioPlayerViewModel? _viewModel;

    public AudioPlayerViewModel ViewModel => _viewModel ??= GetRequiredService<AudioPlayerViewModel>();
}
