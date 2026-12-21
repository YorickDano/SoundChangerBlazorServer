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
    public async Task RestrictiveAllowedHostsProfile_HealthcheckSucceeds_WhileUnlistedHostIsRejected()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Custom container security profile tests require Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);

        await using var container = new SoundChangerContainerBuilder(imageName)
            .WithEnvironment("AllowedHosts", "audio.example.com")
            .WithContainerHealthcheckWait()
            .Build();

        await container.StartAsync(ct);
        await container.RunWithFailureLogsAsync(async () =>
        {
            var probe = await container.ExecAsync(["/usr/local/bin/healthcheck"], ct);
            Assert.Equal(0, probe.ExitCode);

            using var client = ContainerClientFactory.Create(container, handleCookies: false);
            using var response = await client.GetAsync("/health", ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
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

    [Fact]
    public async Task HardenedRuntimeProfile_StreamsDecodeAndMp3ExportUnderSmallTmpfsWithoutEnospc()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Hardened runtime container tests require Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);

        await using var volumes = await ContainerVolumePair.CreateAsync(ct);
        await using var container = new SoundChangerContainerBuilder(imageName)
            .WithVolumes(volumes)
            .WithHardenedRuntime("rw,size=32m,noexec,nosuid,nodev")
            .WithContainerHealthcheckWait()
            .Build();

        await container.StartAsync(ct);
        await container.RunWithFailureLogsAsync(async () =>
        {
            var probeDllPath = Path.Combine(AppContext.BaseDirectory, "HardenedPipelineProbe.dll");
            Assert.True(File.Exists(probeDllPath), $"Expected probe assembly at '{probeDllPath}'.");
            var probeBase64 = Convert.ToBase64String(await File.ReadAllBytesAsync(probeDllPath, ct));

            // Docker Engine rejects `docker cp` / CopyAsync whenever ReadonlyRootfs=true even
            // when the target path is a writable volume, so write the small probe assembly into
            // the mounted App_Data volume via exec + base64, then execute the real
            // SoundChanger.Core.Audio.AudioProcessor streaming pipeline under a 32 MiB /tmp tmpfs.
            // A temp-WAV pipeline would require >42 MiB for the decoded f32 WAV alone and fail with ENOSPC.
            const string script = """
                set -euo pipefail
                out_dir="/app/App_Data/Audio/g_hardened_stream_test"
                mkdir -p "$out_dir"
                trap 'rm -rf "$out_dir"' EXIT

                printf '%s' "$1" | base64 -d > "$out_dir/HardenedPipelineProbe.dll"

                ffmpeg -hide_banner -nostdin -v error -y \
                    -f lavfi -i "sine=frequency=440:sample_rate=44100:duration=120" \
                    -ac 2 -c:a libmp3lame -b:a 128k "$out_dir/source.mp3"

                dotnet exec \
                    --depsfile /app/SoundChangerBlazorServer.deps.json \
                    --runtimeconfig /app/SoundChangerBlazorServer.runtimeconfig.json \
                    "$out_dir/HardenedPipelineProbe.dll" \
                    "$out_dir/source.mp3" \
                    "$out_dir/exported.mp3"

                test -s "$out_dir/exported.mp3"
                test -z "$(find /tmp -maxdepth 1 -name 'soundchanger-*.wav')"
                """;

            var result = await container.ExecAsync(
                ["/bin/bash", "-c", script.ReplaceLineEndings("\n"), "--", probeBase64],
                ct);
            Assert.True(
                result.ExitCode == 0,
                $"Hardened app pipeline streaming export failed (exit {result.ExitCode}). STDOUT: {result.Stdout} STDERR: {result.Stderr}");
        }, ct);
    }
}
