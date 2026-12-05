using Microsoft.AspNetCore.Components;

namespace SoundChanger.Tests.TestHelpers;

internal sealed class FakeNavigationManager : NavigationManager
{
    public FakeNavigationManager(string baseUri = "https://localhost/", string uri = "https://localhost/")
    {
        Initialize(baseUri, uri);
    }

    public string? LastNavigatedUri { get; private set; }

    public bool LastForceLoad { get; private set; }

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        LastNavigatedUri = uri;
        LastForceLoad = options.ForceLoad;
        Uri = ToAbsoluteUri(uri).ToString();
    }
}
