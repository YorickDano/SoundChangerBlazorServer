namespace SoundChanger.Core.Models;

/// <summary>
/// Classifies how a track in a workspace <see cref="Services.AudioLibrary"/> was created.
/// </summary>
public enum AudioFileKind
{
    Original,
    Effect,
    Cut,
    Converted
}
