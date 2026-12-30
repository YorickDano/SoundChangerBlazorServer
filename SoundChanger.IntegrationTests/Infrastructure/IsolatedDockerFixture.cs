namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Lightweight collection fixture for isolated per-test containers (persistence restarts,
/// custom security profiles) that reuses the shared built image without starting an idle SUT stack.
/// </summary>
public sealed class IsolatedDockerFixture
{
    public Task<string> GetAppImageNameAsync(CancellationToken cancellationToken = default) =>
        DockerImageProvider.EnsureImageAsync(cancellationToken);
}
