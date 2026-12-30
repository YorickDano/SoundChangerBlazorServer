namespace SoundChanger.Tests.Testing.Fixtures;

/// <summary>
/// Isolated temporary directory for a single test. Does not perform global SQLite pool
/// flushes on disposal; SQLite tests should use <see cref="TestSqliteDatabase"/> instead.
/// </summary>
internal sealed class TestDirectory : IDisposable
{
    public TestDirectory()
    {
        RootPath = Path.Combine(
            Path.GetTempPath(),
            "soundchanger-tests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(RootPath);
    }

    public string RootPath { get; }

    public string GetFilePath(string relativePath) => Path.Combine(RootPath, relativePath);

    public string SubDirectory(string name)
    {
        var dir = Path.Combine(RootPath, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string WriteText(string relativePath, string content)
    {
        var fullPath = GetFilePath(relativePath);
        EnsureParentDirectory(fullPath);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    public string WriteBytes(string relativePath, ReadOnlySpan<byte> content)
    {
        var fullPath = GetFilePath(relativePath);
        EnsureParentDirectory(fullPath);
        using var stream = File.Create(fullPath);
        stream.Write(content);
        return fullPath;
    }

    public void Dispose()
    {
        if (!Directory.Exists(RootPath))
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(RootPath, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2)
                {
                    Thread.Sleep(25);
                    continue;
                }

                TestContext.Current?.SendDiagnosticMessage(
                    $"TestDirectory failed to delete '{RootPath}': {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
    }

    private static void EnsureParentDirectory(string fullPath)
    {
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }
}
