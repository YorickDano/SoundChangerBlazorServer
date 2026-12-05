namespace SoundChanger.Core.Utils;

public static class FileUtils
{
    public static Task<IList<string>> GetAllFilesContains(string path, string common)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(common);

        if (!Directory.Exists(path))
        {
            return Task.FromException<IList<string>>(
                new ArgumentException("The directory does not exist.", nameof(path)));
        }

        IList<string> matches =
        [
            .. Directory.EnumerateFiles(path)
                        .Where(x => Path.GetFileName(x).Contains(common, StringComparison.OrdinalIgnoreCase))
        ];

        return Task.FromResult(matches);
    }
}
