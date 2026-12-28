using Microsoft.Extensions.Logging;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Optional resource limits and cached metadata passed to <see cref="AudioProcessor"/>
/// rendering methods so input/output duration, byte ceilings, and pre-probed metadata
/// travel together without parameter clumps.
/// </summary>
public readonly record struct AudioProcessingOptions(
    TimeSpan? MaxInputDuration = null,
    TimeSpan? MaxOutputDuration = null,
    long? MaxOutputBytes = null,
    AudioMediaInfo? KnownSourceInfo = null,
    CoverArt? Cover = null,
    TimeSpan? ExpectedOutputDuration = null,
    IProgress<AudioJobProgress>? Progress = null,
    ILogger? Logger = null);
