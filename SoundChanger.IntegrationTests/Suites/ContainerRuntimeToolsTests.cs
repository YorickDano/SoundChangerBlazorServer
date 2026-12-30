using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerRuntimeToolsTests(SoundChangerDockerFixture env)
{
    [Theory]
    [InlineData("ffmpeg", "-version")]
    [InlineData("ffprobe", "-version")]
    [InlineData("yt-dlp", "--version")]
    [InlineData("deno", "--version")]
    public Task LinuxContainer_HasRequiredAudioCliToolsInstalledOnPath(string binary, string versionFlag) =>
        env.RunWithFailureLogsAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync([binary, versionFlag], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.Stdout),
                $"Expected version output from '{binary} {versionFlag}', stderr: {result.Stderr}");
        });

    [Fact]
    public Task LinuxContainer_RunsAsNonRootUser() =>
        env.RunWithFailureLogsAsync(async ct =>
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
        env.RunWithFailureLogsAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["/bin/sh", "-c", $"command -v {binary}"], ct);

            Assert.NotEqual(0, result.ExitCode);
        });

    [Fact]
    public Task LinuxContainer_HealthcheckProbe_Succeeds() =>
        env.RunWithFailureLogsAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["/usr/local/bin/healthcheck"], ct);

            Assert.True(
                result.ExitCode == 0,
                $"Expected /usr/local/bin/healthcheck to succeed, got exit {result.ExitCode}. STDERR: {result.Stderr}");
        });

    [Fact]
    public Task LinuxContainer_PublishesOnlyTargetRidNativeAssets() =>
        env.RunWithFailureLogsAsync(async ct =>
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
        env.RunWithFailureLogsAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(["cat", "/proc/1/comm"], ct);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("tini", result.Stdout.Trim());
        });

    [Fact]
    public Task YtDlp_RunsWithNoexecTmp() =>
        env.RunWithFailureLogsAsync(async ct =>
        {
            var mount = await env.ExecInAppContainerAsync(
                ["/bin/sh", "-c", "awk '$2 == \"/tmp\" { print $4 }' /proc/mounts"],
                ct);
            Assert.Equal(0, mount.ExitCode);
            Assert.Contains("noexec", mount.Stdout, StringComparison.Ordinal);

            var result = await env.ExecInAppContainerAsync(["yt-dlp", "--version"], ct);
            Assert.Equal(0, result.ExitCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.Stdout),
                $"Expected version output from 'yt-dlp --version', stderr: {result.Stderr}");
        });
}
