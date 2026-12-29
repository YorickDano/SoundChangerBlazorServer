using Microsoft.Extensions.Logging;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Optional <c>title</c> and <c>artist</c> container tags written on export for formats that support metadata.
/// </summary>
public readonly record struct AudioMetadata(string? Title = null, string? Artist = null);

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
    AudioMetadata? Metadata = null,
    TimeSpan? ExpectedOutputDuration = null,
    IProgress<AudioJobProgress>? Progress = null,
    ILogger? Logger = null);
