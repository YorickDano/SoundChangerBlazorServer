namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Manages an isolated host directory pair for a container's <c>/app/DataProtectionKeys</c>
/// and <c>/app/App_Data</c> bind mounts with best-effort recursive cleanup on disposal.
/// </summary>
public sealed class ContainerVolumePair : IDisposable
{
    public ContainerVolumePair()
    {
        RootPath = Path.Combine(Path.GetTempPath(), "soundchanger-docker-it", Guid.NewGuid().ToString("N"));
        DataProtectionKeysDir = Path.Combine(RootPath, "dp-keys");
        AppDataDir = Path.Combine(RootPath, "app-data");
        Directory.CreateDirectory(DataProtectionKeysDir);
        Directory.CreateDirectory(AppDataDir);
    }

    public string RootPath { get; }

    public string DataProtectionKeysDir { get; }

    public string AppDataDir { get; }

    public void Dispose()
    {
        if (!Directory.Exists(RootPath))
        {
            return;
        }

        try
        {
            Directory.Delete(RootPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
