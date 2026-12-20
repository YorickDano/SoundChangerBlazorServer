using SoundChanger.Core.Options;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class CutterTestHarness(AudioLimitsOptions? limits = null)
    : TestServiceContainer(audioLimits: limits)
{
    private CutterViewModel? _viewModel;

    public CutterViewModel ViewModel => _viewModel ??= GetRequiredService<CutterViewModel>();
}
