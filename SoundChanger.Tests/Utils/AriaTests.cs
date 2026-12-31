using System.Text.RegularExpressions;

namespace SoundChanger.Tests.Utils;

public partial class AriaTests
{
    [Fact]
    public void Razor_BooleanAriaExpressions_UseExplicitStringValues()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SoundChangerBlazorServer.slnx")))
            root = root.Parent;

        Assert.NotNull(root);
        var host = Path.Combine(root.FullName, "SoundChangerBlazorServer");
        var files = Directory.EnumerateDirectories(host)
            .Where(dir => Path.GetFileName(dir) is not ("bin" or "obj" or "App_Data" or "DataProtectionKeys"))
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.razor", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(host, "*.razor"))
            .ToArray();

        Assert.NotEmpty(files);
        Assert.All(files, file =>
        {
            var match = RawBooleanAria().Match(File.ReadAllText(file));
            Assert.False(match.Success, $"Use Aria.Bool in {Path.GetFileName(file)} for {match.Value}");
        });
    }

    [GeneratedRegex("""\baria-(?:pressed|expanded|invalid|selected|checked|busy|hidden)\s*=\s*["']\s*@""" +
                    """(?!Aria\.Bool\(|null["']|\(\s*(?:null|"true"|"false")\s*\)["'])""", RegexOptions.IgnoreCase)]
    private static partial Regex RawBooleanAria();
}
