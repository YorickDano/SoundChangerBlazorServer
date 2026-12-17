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
        DataProtectionKeysPath = Path.Combine(RootPath, "dp-keys");
        AppDataPath = Path.Combine(RootPath, "app-data");
        Directory.CreateDirectory(DataProtectionKeysPath);
        Directory.CreateDirectory(AppDataPath);
        EnsureContainerWritable();
    }

    public string RootPath { get; }

    public string DataProtectionKeysPath { get; }

    public string AppDataPath { get; }

    /// <summary>
    /// On Linux hosts, temp directories are owned by the test runner UID (e.g. 1001) while the
    /// container runs as non-root <c>$APP_UID</c> (1654). Grant world rwx/rw on these ephemeral
    /// test directories and any pre-seeded files so the container user can write and clean them.
    /// </summary>
    public void EnsureContainerWritable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const UnixFileMode dirMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        const UnixFileMode fileMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

        foreach (var root in new[] { DataProtectionKeysPath, AppDataPath })
        {
            File.SetUnixFileMode(root, dirMode);

            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                File.SetUnixFileMode(dir, dirMode);
            }

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetUnixFileMode(file, fileMode);
            }
        }
    }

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
