using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Volumes;

namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Manages an isolated Docker named volume pair for a container's <c>/app/DataProtectionKeys</c>
/// and <c>/app/App_Data</c> mounts so Docker propagates non-root <c>$APP_UID</c> ownership
/// automatically on every host OS.
/// </summary>
public sealed class ContainerVolumePair : IAsyncDisposable
{
    private ContainerVolumePair(IVolume dataProtectionKeysVolume, IVolume appDataVolume)
    {
        DataProtectionKeysVolume = dataProtectionKeysVolume;
        AppDataVolume = appDataVolume;
    }

    public IVolume DataProtectionKeysVolume { get; }

    public IVolume AppDataVolume { get; }

    public static async Task<ContainerVolumePair> CreateAsync(CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString("N");
        var dataProtectionKeysVolume = new VolumeBuilder()
            .WithName($"soundchanger-it-dp-{id}")
            .Build();
        var appDataVolume = new VolumeBuilder()
            .WithName($"soundchanger-it-appdata-{id}")
            .Build();

        try
        {
            await dataProtectionKeysVolume.CreateAsync(cancellationToken);
            await appDataVolume.CreateAsync(cancellationToken);
            return new ContainerVolumePair(dataProtectionKeysVolume, appDataVolume);
        }
        catch
        {
            await appDataVolume.DisposeAsync();
            await dataProtectionKeysVolume.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await AppDataVolume.DisposeAsync();
        await DataProtectionKeysVolume.DisposeAsync();
    }
}
