using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerRuntimeToolsTests(SoundChangerDockerFixture env)
{
    [Theory]
    [InlineData("ffmpeg", new[] { "-version" })]
    [InlineData("ffprobe", new[] { "-version" })]
    [InlineData("yt-dlp", new[] { "--version" })]
    [InlineData("qjs", new[] { "-e", "console.log('ok')" })]
    public Task LinuxContainer_HasRequiredAudioCliToolsInstalledOnPath(string binary, string[] args) =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync([binary, .. args], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.Stdout),
                $"Expected output from '{binary} {string.Join(' ', args)}', stderr: {result.Stderr}");
        });

    [Fact]
    public Task LinuxContainer_RunsAsNonRootUser() =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["id", "-u"], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.True(
                int.TryParse(result.Stdout.Trim(), out var uid) && uid != 0,
                $"Expected non-root UID, got '{result.Stdout.Trim()}' (stderr: {result.Stderr}).");
        });

    [Theory]
    [InlineData("curl")]
    [InlineData("python3")]
    public Task LinuxContainer_OmitsRemovedBuildAndScriptingTools(string binary) =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["/bin/sh", "-c", $"command -v {binary}"], ct);

            Assert.NotEqual(0, result.ExitCode);
        });

    [Fact]
    public Task LinuxContainer_HealthcheckProbe_Succeeds() =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["/usr/local/bin/healthcheck"], ct);

            Assert.True(
                result.ExitCode == 0,
                $"Expected /usr/local/bin/healthcheck to succeed, got exit {result.ExitCode}. STDERR: {result.Stderr}");
        });

    [Fact]
    public Task LinuxContainer_PublishesOnlyTargetRidNativeAssets() =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(
                ["/bin/sh", "-c", "test \"$(find /app -name libe_sqlite3.so | wc -l)\" -eq 1"],
                ct);

            Assert.True(
                result.ExitCode == 0,
                $"Expected exactly one libe_sqlite3.so under /app, got exit {result.ExitCode}. STDOUT: {result.Stdout} STDERR: {result.Stderr}");
        });

    [Fact]
    public Task Pid1_IsInit() =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["cat", "/proc/1/comm"], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("tini", result.Stdout.Trim());
        });

    [Fact]
    public async Task YtDlp_RunsWithNoexecTmp()
    {
        Assert.SkipUnless(
            env.SupportsContainerControl,
            "Hardened runtime container tests require Testcontainers mode.");

        var ct = TestContext.Current.CancellationToken;
        var imageName = await env.GetAppImageNameAsync(ct);

        await using var volumes = await ContainerVolumePair.CreateAsync(ct);
        await using var container = new SoundChangerContainerBuilder(imageName)
            .WithVolumes(volumes)
            .WithHardenedRuntime("rw,size=64m,noexec,nosuid,nodev")
            .WithContainerHealthcheckWait()
            .Build();

        await container.StartAsync(ct);
        await container.RunWithFailureLogsAsync(async () =>
        {
            var result = await container.ExecAsync(["yt-dlp", "--version"], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.Stdout),
                $"Expected version output from 'yt-dlp --version', stderr: {result.Stderr}");
        }, ct);
    }

    private Task RunContainerExecTestAsync(Func<CancellationToken, Task> testBody)
    {
        var ct = TestContext.Current.CancellationToken;
        return env.RunWithFailureLogsAsync(async () =>
        {
            Assert.SkipUnless(
                env.SupportsContainerControl,
                "Container exec requires Testcontainers mode (Docker socket access).");

            await testBody(ct);
        }, ct);
    }
}
