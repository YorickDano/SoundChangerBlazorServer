using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class LayoutTestHarness(AudioLimitsOptions? limits = null)
    : TestServiceContainer(audioLimits: limits)
{
    private LayoutViewModel? _viewModel;

    public LayoutViewModel ViewModel => _viewModel ??= GetRequiredService<LayoutViewModel>();

    public LayoutTestHarness WithAntiforgeryToken(string token)
    {
        AntiforgeryToken.Initialize(token);
        return this;
    }

    public LayoutTestHarness WithoutWorkspace() =>
        this.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IUserWorkspace>(_ => null!)));
}
