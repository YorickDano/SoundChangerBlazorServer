namespace SoundChanger.Core.Options;

/// <summary>
/// Runtime storage root used by the audio library. The web host supplies the
/// application's App_Data/Audio directory, while tests can point at a temporary directory.
/// </summary>
public sealed class AudioStorageOptions
{
    public required string RootPath { get; init; }
}
