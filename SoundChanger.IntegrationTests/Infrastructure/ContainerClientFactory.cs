using System.Net;
using DotNet.Testcontainers.Containers;

namespace SoundChanger.IntegrationTests.Infrastructure;

public static class ContainerClientFactory
{
    public static Uri GetHttpBaseUri(
        IContainer container,
        int containerPort = SoundChangerContainerBuilder.ContainerHttpPort) =>
        new($"http://{container.Hostname}:{container.GetMappedPublicPort(containerPort)}");

    public static HttpClient Create(
        Uri baseAddress,
        bool handleCookies = true,
        bool allowAutoRedirect = false,
        CookieContainer? cookieContainer = null)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = handleCookies,
            CookieContainer = cookieContainer ?? new CookieContainer()
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public static HttpClient CreateForContainer(
        IContainer container,
        bool handleCookies = true,
        bool allowAutoRedirect = false) =>
        Create(GetHttpBaseUri(container), handleCookies, allowAutoRedirect);
}
