namespace SoundChanger.Core.Models;

/// <summary>
/// Defines whether the selected time range is kept (trimmed) or removed from the track.
/// </summary>
public enum AudioCutMode
{
    /// <summary>
    /// Keep only the selected segment [StartSeconds..EndSeconds].
    /// </summary>
    KeepSelection = 0,

    /// <summary>
    /// Remove the selected segment [StartSeconds..EndSeconds] and stitch the surrounding audio.
    /// </summary>
    RemoveSelection = 1
}
