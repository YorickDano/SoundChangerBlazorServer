namespace SoundChanger.Core.Models;

/// <summary>One committed operation. Cut coordinates refer to the audio entering that step.</summary>
internal abstract record AudioEdit
{
    internal sealed record Effects(AudioEffectsSettings Settings) : AudioEdit;
    internal sealed record Cut(AudioCutSettings Settings, TimeSpan InputDuration) : AudioEdit;
}
