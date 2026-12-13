using SoundChanger.Core.Options;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class StudioPlayerDockTestHarness(AudioLimitsOptions? limits = null)
    : TestServiceContainer(audioLimits: limits)
{
    private StudioPlayerDockViewModel? _viewModel;

    public StudioPlayerDockViewModel ViewModel => _viewModel ??= GetRequiredService<StudioPlayerDockViewModel>();
}
