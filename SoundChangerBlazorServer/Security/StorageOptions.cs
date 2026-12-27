namespace SoundChangerBlazorServer.Security;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public string? AudioPath { get; set; }

    public string? DatabasePath { get; set; }
}
