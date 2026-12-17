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
        using var volumes = new ContainerVolumePair();

        // Pre-seed a sentinel DB file in /app/App_Data and an ephemeral audio file in /app/App_Data/Audio
        // to verify container restart preserves account storage while AudioCleaner cleans Audio/.
        var persistedDbPath = Path.Combine(volumes.AppDataPath, "youtube-cache.db");
        await File.WriteAllTextAsync(persistedDbPath, "persisted-db-sentinel", ct);
        var ephemeralAudioDir = Path.Combine(volumes.AppDataPath, "Audio", "g_staleworkspace123456");
        Directory.CreateDirectory(ephemeralAudioDir);
        var ephemeralTrackPath = Path.Combine(ephemeralAudioDir, "stale.wav");
        await File.WriteAllTextAsync(ephemeralTrackPath, "stale-audio", ct);
        volumes.EnsureContainerWritable();

        string rawCookiePair = string.Empty;

        // 1. Start container #1 and mint a DataProtection-encrypted sc_ws cookie.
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
            }, ct);
        }

        Assert.NotEmpty(Directory.GetFiles(volumes.DataProtectionKeysPath, "key-*.xml"));
        Assert.True(File.Exists(persistedDbPath));
        Assert.False(File.Exists(ephemeralTrackPath));

        // 2. Start container #2 over the same volumes: old sc_ws cookie stays valid and App_Data DB stays intact.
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
                Assert.Equal("persisted-db-sentinel", await File.ReadAllTextAsync(persistedDbPath, ct));
            }, ct);
        }
    }
}
