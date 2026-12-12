namespace SoundChanger.Tests.Testing.Fixtures;

/// <summary>
/// Isolated temporary directory for a single test. Does not perform global SQLite pool
/// flushes on disposal; SQLite tests should use <see cref="SqliteTestDatabase"/> instead.
/// </summary>
internal sealed class TestDirectory : IDisposable
{
    public TestDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "soundchanger-tests",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string relativePath) => System.IO.Path.Combine(Path, relativePath);

    public string SubDirectory(string name)
    {
        var dir = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string WriteText(string relativePath, string content)
    {
        var fullPath = File(relativePath);
        EnsureParentDirectory(fullPath);
        System.IO.File.WriteAllText(fullPath, content);
        return fullPath;
    }

    public string WriteBytes(string relativePath, ReadOnlySpan<byte> content)
    {
        var fullPath = File(relativePath);
        EnsureParentDirectory(fullPath);
        using var stream = System.IO.File.Create(fullPath);
        stream.Write(content);
        return fullPath;
    }

    public void Dispose()
    {
        if (!Directory.Exists(Path))
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < 2)
            {
                Thread.Sleep(25);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private static void EnsureParentDirectory(string fullPath)
    {
        var parent = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }
}
