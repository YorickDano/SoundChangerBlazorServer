namespace SoundChanger.Core.Options;

/// <summary>
/// Runtime paths used by the audio library. The web project supplies the
/// application's web root, while tests can point at a temporary directory.
/// </summary>
public sealed class AudioStorageOptions
{
    public required string RootPath { get; init; }

    /// <summary>
    /// Optional directory containing external executables (ffmpeg, yt-dlp).
    /// Falls back to <see cref="RootPath"/> when unset so tests and simple
    /// configurations keep working.
    /// </summary>
    public string? ToolsPath { get; init; }

    public string EffectiveToolsPath =>
        string.IsNullOrWhiteSpace(ToolsPath) ? RootPath : ToolsPath;
}
