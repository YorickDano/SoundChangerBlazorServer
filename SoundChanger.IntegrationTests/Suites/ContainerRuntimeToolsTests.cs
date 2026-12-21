using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerRuntimeToolsTests(SoundChangerDockerFixture env)
{
    [Theory]
    [InlineData("ffmpeg", "-version")]
    [InlineData("ffprobe", "-version")]
    [InlineData("yt-dlp", "--version")]
    public Task LinuxContainer_HasRequiredAudioCliToolsInstalledOnPath(string binary, string versionFlag) =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync([binary, versionFlag], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.Stdout),
                $"Expected version output from '{binary} {versionFlag}', stderr: {result.Stderr}");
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
