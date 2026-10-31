namespace SoundChanger.Core.Options;

/// <summary>
/// Runtime paths used by the audio library. The web project supplies the
/// application's web root, while tests can point at a temporary directory.
/// </summary>
public sealed class AudioStorageOptions
{
    public required string RootPath { get; init; }
}
