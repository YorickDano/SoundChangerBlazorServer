namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Lightweight collection fixture for isolated per-test containers (persistence restarts,
/// custom security profiles) that reuses the shared built image without starting an idle SUT stack.
/// </summary>
public sealed class IsolatedDockerFixture
{
    private readonly TestEnvironmentConfig _config = TestEnvironmentConfig.FromEnvironment();

    public bool SupportsContainerControl => !_config.IsExternalMode;

    public Task<string> GetAppImageNameAsync(CancellationToken cancellationToken = default) =>
        DockerImageProvider.EnsureImageAsync(_config, cancellationToken);
}
