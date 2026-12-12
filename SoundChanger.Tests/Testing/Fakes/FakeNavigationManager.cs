using Microsoft.AspNetCore.Components;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeNavigationManager : NavigationManager
{
    private readonly List<(string Uri, bool ForceLoad)> _navigations = [];

    public FakeNavigationManager(string baseUri = "https://localhost/", string uri = "https://localhost/")
    {
        Initialize(baseUri, uri);
    }

    public string? LastNavigatedUri { get; private set; }

    public bool LastForceLoad { get; private set; }

    public IReadOnlyList<(string Uri, bool ForceLoad)> Navigations => _navigations;

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        LastNavigatedUri = uri;
        LastForceLoad = options.ForceLoad;
        _navigations.Add((uri, options.ForceLoad));
        Uri = ToAbsoluteUri(uri).ToString();
    }
}
