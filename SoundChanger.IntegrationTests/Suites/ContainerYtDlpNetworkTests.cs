using SoundChanger.IntegrationTests.Infrastructure;

namespace SoundChanger.IntegrationTests.Suites;

[Collection(DockerCollections.Default)]
public sealed class ContainerYtDlpNetworkTests(SoundChangerDockerFixture env)
{
    private const string PublicSmokeVideoUrl = "https://www.youtube.com/watch?v=jNQXAC9IVRw";

    [Fact(Explicit = true)]
    public Task YtDlp_SimulatesPublicVideo() =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(
                ["yt-dlp", "--ignore-config", "--no-plugin-dirs", "--simulate", "--", PublicSmokeVideoUrl],
                ct);

            Assert.True(
                result.ExitCode == 0,
                $"Expected yt-dlp simulate to succeed, got exit {result.ExitCode}. STDERR: {result.Stderr}");
        });

    [Fact(Explicit = true)]
    public Task YtDlp_DownloadsSmallAudio() =>
        RunContainerExecTestAsync(async ct =>
        {
            var result = await env.ExecInAppContainerAsync(
                [
                    "/bin/sh",
                    "-c",
                    $"trap 'rm -f /tmp/smoke.*' EXIT; rm -f /tmp/smoke.* && yt-dlp --ignore-config --no-plugin-dirs -f worstaudio --max-filesize 5M -o '/tmp/smoke.%(ext)s' -- '{PublicSmokeVideoUrl}' && test -n \"$(find /tmp -maxdepth 1 -name 'smoke.*' -size +0c)\""
                ],
                ct);

            Assert.True(
                result.ExitCode == 0,
                $"Expected yt-dlp smoke download to produce a non-empty file, got exit {result.ExitCode}. STDOUT: {result.Stdout} STDERR: {result.Stderr}");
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
