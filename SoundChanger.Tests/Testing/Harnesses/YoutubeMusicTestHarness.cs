using Microsoft.Extensions.Time.Testing;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Testing.Harnesses;

internal sealed class YoutubeMusicTestHarness(FakeTimeProvider? clock = null)
    : TestServiceContainer(clock: clock)
{
    private YoutubeMusicViewModel? _viewModel;

    public YoutubeMusicViewModel ViewModel => _viewModel ??= GetRequiredService<YoutubeMusicViewModel>();

    public YoutubeMusicTestHarness AsAuthenticated(string userId = "google:user-1") =>
        this.WithUser(FakeUserContext.Authenticated(userId));

    public YoutubeMusicTestHarness AsGuest() =>
        this.WithUser(FakeUserContext.Guest());

    public override void Dispose()
    {
        _viewModel?.Dispose();
        base.Dispose();
    }

    public override ValueTask DisposeAsync()
    {
        _viewModel?.Dispose();
        return base.DisposeAsync();
    }
}
