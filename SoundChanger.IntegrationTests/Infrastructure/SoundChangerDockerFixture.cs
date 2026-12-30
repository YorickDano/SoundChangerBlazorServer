using DotNet.Testcontainers.Containers;

namespace SoundChanger.IntegrationTests.Infrastructure;

public sealed record ContainerExecOutput(long ExitCode, string Stdout, string Stderr);

/// <summary>
/// Shared collection fixture managing a single hardened SoundChanger Docker container
/// with isolated ephemeral volumes for <c>App_Data</c> and <c>DataProtectionKeys</c>.
/// </summary>
public sealed class SoundChangerDockerFixture : IAsyncLifetime
{
    private ContainerVolumePair? _volumes;
    private IContainer? _appContainer;

    public Uri BaseAddress { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var imageName = await DockerImageProvider.EnsureImageAsync();
        _volumes = await ContainerVolumePair.CreateAsync();

        using var builder = new SoundChangerContainerBuilder(imageName)
            .WithVolumes(_volumes);
        _appContainer = builder.Build();
        await _appContainer.StartAsync();

        BaseAddress = ContainerClientFactory.GetHttpBaseUri(_appContainer);
    }

    public HttpClient CreateClient(bool handleCookies = true, bool allowAutoRedirect = false) =>
        ContainerClientFactory.Create(BaseAddress, handleCookies, allowAutoRedirect);

    public async Task<string> GetAppContainerLogsAsync(CancellationToken cancellationToken = default)
    {
        var (stdout, stderr) = await _appContainer!.GetLogsAsync(ct: cancellationToken);
        return $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}";
    }

    public async Task<ContainerExecOutput> ExecInAppContainerAsync(
        IList<string> command,
        CancellationToken cancellationToken = default)
    {
        var result = await _appContainer!.ExecAsync(command, cancellationToken);
        return new ContainerExecOutput(result.ExitCode ?? -1, result.Stdout, result.Stderr);
    }

    public async ValueTask DisposeAsync()
    {
        if (_appContainer is not null)
        {
            await _appContainer.DisposeAsync();
        }

        if (_volumes is not null)
        {
            await _volumes.DisposeAsync();
        }
    }
}
