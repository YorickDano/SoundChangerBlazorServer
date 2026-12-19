using System.Net;
using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Isolated)]
public sealed class ContainerPersistenceTests(IsolatedDockerFixture env)
{
    [Fact]
    public async Task PersistedVolumes_PreserveDataProtectionKeysAndAppDataWhileClearingEphemeralAudioOnRestart()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Container lifecycle persistence test requires Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);
        await using var volumes = await ContainerVolumePair.CreateAsync(ct);

        string rawCookiePair = string.Empty;

        // 1. Start container #1, mint a DataProtection-encrypted sc_ws cookie, and seed
        //    a persistent sentinel in /app/App_Data plus an ephemeral audio file in /app/App_Data/Audio.
        await using (var firstContainer = new SoundChangerContainerBuilder(imageName)
            .WithVolumes(volumes)
            .Build())
        {
            await firstContainer.StartAsync(ct);
            await firstContainer.RunWithFailureLogsAsync(async () =>
            {
                using var client1 = ContainerClientFactory.Create(firstContainer);
                using var home1 = await client1.GetAsync("/", ct);
                Assert.Equal(HttpStatusCode.OK, home1.StatusCode);
                var cookieValue = HttpCookieAssertions.ExtractCookieValue(home1, HttpCookieAssertions.WorkspaceCookieName);
                rawCookiePair = $"{HttpCookieAssertions.WorkspaceCookieName}={cookieValue}";

                var keyCheck = await firstContainer.ExecAsync(
                    ["sh", "-c", "ls /app/DataProtectionKeys/key-*.xml"],
                    ct);
                Assert.Equal(0, keyCheck.ExitCode);
                Assert.False(string.IsNullOrWhiteSpace(keyCheck.Stdout));

                var seedResult = await firstContainer.ExecAsync(
                    [
                        "sh",
                        "-c",
                        "mkdir -p /app/App_Data/Audio/g_staleworkspace123456 && printf 'persisted-db-sentinel' > /app/App_Data/youtube-cache.db && printf 'stale-audio' > /app/App_Data/Audio/g_staleworkspace123456/stale.wav"
                    ],
                    ct);
                Assert.Equal(0, seedResult.ExitCode);
            }, ct);
        }

        // 2. Start container #2 over the same named volumes: old sc_ws cookie stays valid,
        //    App_Data sentinel stays intact, and StorageCleanupWorker removes ephemeral Audio/ files on startup.
        await using (var secondContainer = new SoundChangerContainerBuilder(imageName)
            .WithVolumes(volumes)
            .Build())
        {
            await secondContainer.StartAsync(ct);
            await secondContainer.RunWithFailureLogsAsync(async () =>
            {
                using var client2 = ContainerClientFactory.Create(secondContainer, handleCookies: false);
                using var request = new HttpRequestMessage(HttpMethod.Get, "/");
                request.Headers.Add("Cookie", rawCookiePair);
                using var home2 = await client2.SendAsync(request, ct);

                Assert.Equal(HttpStatusCode.OK, home2.StatusCode);
                Assert.False(
                    HttpCookieAssertions.HasSetCookie(home2, HttpCookieAssertions.WorkspaceCookieName),
                    "Container #2 re-minted sc_ws cookie — DataProtection keys did not persist across restart.");

                var dbCheck = await secondContainer.ExecAsync(["cat", "/app/App_Data/youtube-cache.db"], ct);
                Assert.Equal(0, dbCheck.ExitCode);
                Assert.Equal("persisted-db-sentinel", dbCheck.Stdout);

                var audioCheck = await secondContainer.ExecAsync(
                    ["test", "-e", "/app/App_Data/Audio/g_staleworkspace123456/stale.wav"],
                    ct);
                Assert.NotEqual(0, audioCheck.ExitCode);
            }, ct);
        }
    }
}
