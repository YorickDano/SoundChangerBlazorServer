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
        env.RunWithFailureLogsAsync(async () =>
        {
            Assert.SkipUnless(
                env.SupportsContainerControl,
                "Container exec requires Testcontainers mode (Docker socket access).");

            var result = await env.ExecInAppContainerAsync(
                [binary, versionFlag],
                TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);
            Assert.False(
                string.IsNullOrWhiteSpace(result.Stdout),
                $"Expected version output from '{binary} {versionFlag}', stderr: {result.Stderr}");
        }, TestContext.Current.CancellationToken);
}
