using System.Net;
using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Isolated)]
public sealed class ContainerSecurityProfilesTests(IsolatedDockerFixture env)
{
    [Fact]
    public async Task RequireSignInProfile_ProtectsPagesAndMediaWhileKeepingHealthAndUnconfiguredErrorAccessible()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Custom container security profile tests require Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);

        await using var container = new SoundChangerContainerBuilder(imageName)
            .WithRequireSignIn("owner@example.com")
            .WithEnvironment("Google__ClientId", string.Empty)
            .WithEnvironment("Google__ClientSecret", string.Empty)
            .Build();

        await container.StartAsync(ct);
        await container.RunWithFailureLogsAsync(async () =>
        {
            using var client = ContainerClientFactory.Create(container, handleCookies: false);

            await DockerTestAssertions.AssertHealthOkAsync(client, ct);

            using var home = await client.GetAsync("/", ct);
            Assert.True(home.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

            using var media = await client.GetAsync("/media/x.mp3", ct);
            Assert.True(media.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized);

            using var login = await client.GetAsync("/auth/google/login", ct);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/auth/error?reason=unconfigured", login.Headers.Location?.ToString());

            using var errorPage = await client.GetAsync(login.Headers.Location!, ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, errorPage.StatusCode);
        }, ct);
    }

    [Fact]
    public async Task NetworkAllowlistProfile_BlocksRequestsOutsideConfiguredCidrWith403()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Custom container security profile tests require Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);

        await using var container = new SoundChangerContainerBuilder(imageName)
            .WithAllowedNetworks("203.0.113.0/24")
            .WithContainerHealthcheckWait()
            .Build();

        await container.StartAsync(ct);
        await container.RunWithFailureLogsAsync(async () =>
        {
            var probe = await container.ExecAsync(["/usr/local/bin/healthcheck"], ct);
            Assert.Equal(0, probe.ExitCode);

            using var client = ContainerClientFactory.Create(container, handleCookies: false);
            using var response = await client.GetAsync("/health", ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }, ct);
    }

    [Fact]
    public async Task ReverseProxyProfile_EnforcesNetworkAllowlistUsingForwardedClientIp()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Custom container security profile tests require Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);

        await using var container = new SoundChangerContainerBuilder(imageName)
            .WithReverseProxy("0.0.0.0/0", "::/0")
            .WithAllowedNetworks("198.51.100.0/24")
            .WithContainerHealthcheckWait()
            .Build();

        await container.StartAsync(ct);
        await container.RunWithFailureLogsAsync(async () =>
        {
            var probe = await container.ExecAsync(["/usr/local/bin/healthcheck"], ct);
            Assert.Equal(0, probe.ExitCode);

            using var client = ContainerClientFactory.Create(container, handleCookies: false);

            using var direct = await client.GetAsync("/health", ct);
            Assert.Equal(HttpStatusCode.Forbidden, direct.StatusCode);

            using var allowedReq = new HttpRequestMessage(HttpMethod.Get, "/health");
            allowedReq.Headers.Add("X-Forwarded-For", "198.51.100.42");
            using var allowedResp = await client.SendAsync(allowedReq, ct);
            Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);

            using var deniedReq = new HttpRequestMessage(HttpMethod.Get, "/health");
            deniedReq.Headers.Add("X-Forwarded-For", "203.0.113.5");
            using var deniedResp = await client.SendAsync(deniedReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, deniedResp.StatusCode);
        }, ct);
    }
}
