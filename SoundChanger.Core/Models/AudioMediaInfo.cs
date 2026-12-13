namespace SoundChanger.Core.Models;

public readonly record struct AudioMediaInfo(TimeSpan Duration, int SampleRateHz, int Channels);
