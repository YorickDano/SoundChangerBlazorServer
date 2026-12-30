using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;

namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Builds or resolves the SoundChanger production Docker image at most once per test process,
/// so both <see cref="SoundChangerDockerFixture"/> and <see cref="IsolatedDockerFixture"/>
/// reuse the same image without duplicate Docker builds.
/// </summary>
internal static class DockerImageProvider
{
    public const string PrebuiltImageEnvVar = "SOUNDCHANGER_TEST_IMAGE";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static IFutureDockerImage? _builtImage;
    private static string? _resolvedImageName;

    public static async Task<string> EnsureImageAsync(CancellationToken cancellationToken = default)
    {
        if (_resolvedImageName is not null)
        {
            return _resolvedImageName;
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (_resolvedImageName is not null)
            {
                return _resolvedImageName;
            }

            var prebuiltImage = Environment.GetEnvironmentVariable(PrebuiltImageEnvVar);
            if (!string.IsNullOrWhiteSpace(prebuiltImage))
            {
                _resolvedImageName = prebuiltImage.Trim();
                return _resolvedImageName;
            }

            var repoRoot = LocateRepositoryRoot();
            _builtImage = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(repoRoot)
                .WithDockerfile("SoundChangerBlazorServer/Dockerfile")
                .WithName($"soundchanger-it:{Guid.NewGuid():N}")
                .WithDeleteIfExists(true)
                .Build();

            await _builtImage.CreateAsync(cancellationToken);
            _resolvedImageName = _builtImage.FullName;
            return _resolvedImageName;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "SoundChangerBlazorServer.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate SoundChangerBlazorServer.slnx above '{AppContext.BaseDirectory}'.");
    }
}
