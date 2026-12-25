using Microsoft.AspNetCore.Components;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeNavigationManager : NavigationManager
{
    private readonly List<(string Uri, bool ForceLoad, bool ReplaceHistoryEntry)> _navigations = [];

    public FakeNavigationManager(string baseUri = "https://localhost/", string uri = "https://localhost/")
    {
        Initialize(baseUri, uri);
    }

    public string? LastNavigatedUri { get; private set; }

    public bool LastForceLoad { get; private set; }

    public bool LastReplace { get; private set; }

    public IReadOnlyList<(string Uri, bool ForceLoad, bool ReplaceHistoryEntry)> Navigations => _navigations;

    public void FollowLink(string uri)
    {
        Uri = ToAbsoluteUri(uri).ToString();
        NotifyLocationChanged(isInterceptedLink: true);
    }

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        LastNavigatedUri = uri;
        LastForceLoad = options.ForceLoad;
        LastReplace = options.ReplaceHistoryEntry;
        _navigations.Add((uri, options.ForceLoad, options.ReplaceHistoryEntry));
        Uri = ToAbsoluteUri(uri).ToString();
    }
}
